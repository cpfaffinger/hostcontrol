# HostControl API

HostControl manages Docker workloads on many servers. Every server runs a HostControl **agent**; this **hub** talks
to the agents and offers this REST API. Everything the web UI can read or do is available here.

- Base URL: `{{BASE}}/api/v1`
- OpenAPI 3.1 description: `{{BASE}}/api/v1/openapi.json` (machine-readable, every operation with its required scope)
- This guide: `{{BASE}}/api/v1/guide.md` (also linked from `{{BASE}}/api/v1`, `{{BASE}}/llms.txt`, every 401
  answer and its `Link` header)
- JSON in and out, property names in camelCase, times in ISO 8601 (UTC), numbers as JSON numbers. Unknown fields in a
  request body are refused (`400` naming the field), so a misspelled one is not silently ignored.
- In the OpenAPI document every operation carries `x-required-scope`, `x-minimum-role` and `x-all-servers-only`.

## Authentication

Send a personal access token in every request:

```
Authorization: Bearer hct_...
```

Tokens are created by a person in the web UI under **API** (`{{BASE}}/Tokens`). They cannot be created through
the API. A token acts as the user who created it and is shown only once. Treat it like a password.

Call `GET /api/v1/me` first: it tells you the owner, their role, the scopes you can use right now and whether the
token is limited to certain servers.

## Permissions

A token carries **scopes**. What it may do is the intersection of its scopes and the **current role** of its owner
(viewer < operator < admin). When an owner is demoted, their tokens lose the scopes the new role does not allow
at once; when the owner is deleted, their tokens are deleted.

| Scope | Lowest role | Allows |
|---|---|---|
{{SCOPES}}

Presets in the UI: **read** = all read scopes of the role, **read/write** = every scope the role allows except
`production:control` and `users:write`, or a custom selection. Those two are only given on purpose.
`production:control` is needed *in addition* for

- any action (start, stop, restart, backups, updates and update checks) on a production unit,
- changing the monitoring of a production unit, or of a server that has production units,
- unmarking or removing a production server,
- making somebody operator or admin, and a one-time code for an operator or admin (also for yourself).

A token can also be **limited to servers**: other servers then answer 404, and calls that are not about one server
(adding servers, users) are refused.

Missing scope: `403` with a message naming the scope.

## Concepts

- **Server**: a host with an agent, addressed by its **name** (e.g. `web1`) or id. A new server is *not enrolled*
  until its install command ran on the host; unit calls on it answer `409`.
- **Unit**: something that runs on a server, addressed by **kind** and **name**:
  - `dockerweb`: a dockerweb stage (web application with database), has backups.
  - `compose`: a docker compose project.
- **Production units**: a dockerweb stage with profile `prd`, or any unit on a server marked as production
  (`production: true` in `getServer`). For them: stop, restart and restore need a confirmation, backup deletion
  is refused, and the token needs scope `production:control` besides the scope of the action (`403` otherwise).
  Dockerweb stages are `dev` or `prd`; compose projects have no profile and are production only on a production
  server.
- **allowedActions** in `getUnit` lists what the agent permits for the unit. Check it before acting; on a
  production server the hub additionally refuses `backup-delete`.
- **Backups**: ten slots `0`-`9` per dockerweb stage. `save` replaces what is in the slot; with the body
  `{"overwrite": false}` it answers `409` instead when the slot already holds a backup. `restore` overwrites the stage.
- **Jobs**: start, stop, restart, backup save and backup restore run as jobs on the agent. The action answers `202`
  with a job at once; follow it with `GET /servers/{server}/jobs/{id}?wait=60`, which returns as soon as the job
  has finished (state `succeeded` or `failed`, with `exitCode` and `output`), or after the wait with state
  `running` (then ask again). Only one job per unit runs at a time (`409` otherwise). The job's `action` is
  `start`, `stop`, `restart`, `backup-save N` or `backup-restore N` (N = slot). Finished jobs are kept for 24 hours
  but are lost when the agent restarts (`404`): then read the unit and the audit log instead of repeating the
  action.
- **Deleting a backup** is not a job: it answers `200` with a message once the files are gone.
- **A finished job is not a healthy unit**: start and restart jobs end when systemd has (re)started the unit; the
  containers then still need time. Afterwards poll `getUnit` every few seconds until `summary.state` is `running`
  and `summary.health` is `healthy` (or null, when the unit has no health check). This usually takes 5-60 s;
  `unhealthy` or no change after a few minutes means something is wrong: read the logs.
- **States** of a unit: `running`, `partial` (some containers down), `stopped` (containers exist, none runs),
  `missing` (no containers). Stopping removes the containers, so a stopped unit normally shows `state: missing`
  with `unitActive: inactive`. `health`: `healthy`, `unhealthy`, `starting` or null (no health check).
- **Logs** (`.../logs?tail=N`): the last N lines of each container of the unit, since the container was created.
  Right after a start there are only a few lines.

## Agents and their updates

Each server's agent runs the build the hub ships. The hub checks every agent when it starts and every 30 minutes
and **updates outdated agents by itself** (audit user `auto`): other servers first, production servers one after the
other, only once the build has run for an hour on a server without production and only if its update failed nowhere
(`build.state` stays `outdated` until then, `build.detail` says what it waits for). Admins can order it any time with
`POST /servers/{server}/agent/update`. The hub never updates an agent while a job of one of its units runs. During
an update the agent restarts and is unreachable for up to a minute: calls for that server then answer `503`.
Wait a few seconds and retry. Results of finished jobs are lost with the restart.

To move an agent to another DNS name, `PUT /servers/{server}/agent-url` with `{"agentUrl": "https://…"}`; the answer's
`hostCommand` must then run as root on the host (it rewrites the nginx vhost; the agent keeps its key), and the DNS
name must point at the host. Until both are done, calls for that server answer `503`.

`GET /servers/{server}/agent` asks the agent live (host, Docker version, disk space, clock skew, build).
`GET /servers/{server}` shows what the hub last learned (`build.checkedAt`). `build.state`:

| State | Meaning | What to do |
|---|---|---|
| `current` | runs the hub's build | nothing |
| `outdated` | an update is due | nothing, the hub orders it (or `agent/update`) |
| `updating` | update in progress | wait up to a minute |
| `failed` | the last update failed, see `build.detail` | tell an admin; `agent/update` retries |
| `unsupported` | too old to be updated remotely | an admin runs the install command once |
| `unreachable` | the agent did not answer | check again later; tell an admin if it lasts |
| `unknown` | not checked since the hub started | call `GET /servers/{server}/agent` |

Compare builds by `info.revision` (commit id); `info.version` changes only with releases.

## Monitoring

Every agent watches the units of its host itself, also while the hub is down. How a unit is checked belongs to
the unit: `GET /servers/{server}/units/{kind}/{name}/monitor` shows its `mode` (`containers`: running, not
`unhealthy`; `url`: every one of `urls` must answer 2xx; `off`), `autoRestart`, its current state and its latest
events; `PUT` the same path with `{"mode": "url", "urls": ["http://127.0.0.1:28001/health.php"]}` changes it.
What applies to all units of a server (on/off, interval, attempts, restart limit, mail) is in
`GET /servers/{server}/monitor`. After `attempts` failures in a row the agent restarts it through its systemd service, at most
`maxRestarts` times per `restartWindowMinutes`, and mails `mailTo`. `units[].status`:

| Status | Meaning |
|---|---|
| `ok` | healthy |
| `failing` | down and not restarted (autoRestart off, the restart failed, or docker or systemd did not answer; see `detail`) |
| `restarted` | restarted by the monitor, not healthy yet |
| `suspended` | restart limit reached; the agent waits for a person |
| `stopped` | its systemd service is not active: stopped on purpose, not checked |
| `busy` | a job of the unit or an agent update runs; skipped this round |
| `off`, `pending` | not watched / not checked yet |

A unit in `failing` or `suspended` needs a person: look at its logs and recent changes (see **Investigate a
problem**) instead of restarting it in a loop. To change the server-wide values, `GET` the settings, change the
fields and `PUT` the whole `settings` object back (`PUT /servers/{server}/monitor`, scope `servers:write`); `enabled` must
be in it. A unit the server does not have answers `404`; only `{"mode": "off"}` works for it when it left a check behind
(renamed or removed unit), and removes that. The monitor's own events (restarts, recoveries) are in the audit log as
user `monitor`.

## Images of dockerweb stages

`GET /servers/{server}/images` shows for every dockerweb stage the image it runs (`version`, `digest`) and the
newest build of its tag in the registry (`latestVersion`, `latestDigest`); `state` is `current`, `update`,
`unknown` (registry could not tell) or `missing` (no container). `POST /servers/{server}/units/dockerweb/{name}/image-update`
updates one stage as a job: pull, recreate the container if the image changed, wait for healthy, otherwise back to
the old image. The job's last output line is `[hostcontrol-result] {"result": "updated" | "current" | "rolled-back" |
"rollback-failed" | "failed" | "skipped", ...}`. `rollback-failed`: the new image did not get healthy and the old one could
not be brought back - the unit is probably down, tell a person. `failed` says nothing about the image (pull or agent
problem). Production units need `{"confirm": "<unit name>"}` (428 otherwise). The hub also
updates by itself at night (`autoHold` says why a stage waits: production delay, an earlier failure,
`DOCKERWEB_AUTOUPDATE=0`). It tries again after a `failed`; only `rolled-back` and `rollback-failed` hold the image back.

While another stage of the same host with the same tag has to wait, the tag keeps naming the image it named before the
update: the updated stage runs the new image, and a restart of the waiting one does not install it. But a restart of
the updated stage starts the old image again, too, until the others have been updated; the `detail` of the update says
so. Do not restart a stage "to be sure" after its update.

Every update is kept: `GET /image-updates?server=web1&unit=shop`; the entry is there from the start, with result
`running` until the job has finished. An update that was ordered in a list and could not be started has the result
`skipped` with the reason.

Do not update production stages on your own initiative; a newer image reaches them automatically once newer
images have run on servers without production for the delay.

## Updates of compose projects

`GET /servers/{server}/compose` lists every compose project with its containers: the image each one runs and
`outdated` when its reference already points at a newer image on the host (pulled or built by hand, not applied yet), plus
`lastRun`, the last update or check. Whether the registry or a build has something new is only known after a check:
`POST /servers/{server}/units/compose/{name}/compose-update?check=true` pulls and builds and recreates nothing (result
`pending` when something is new). The tags stay at the images that run, so a restart does not install what was only
checked, and `outdated` stays false: look at `lastRun`. Without `check` the job also recreates only the containers whose
image changed, waits until the project is healthy and otherwise puts the old images back. The job's last output line is
`[hostcontrol-compose] {"result": "updated" | "current" | "pending" | "held" | "partial" | "rolled-back" |
"rollback-failed" | "failed" | "skipped", "changes": [...], "errors": [...], "held": [...]}` (`partial`: applied, but a pull or
build failed; `rollback-failed`: the old images could not be brought back, tell a person). On production servers
an update needs `{"confirm": "<project name>"}` and scope `production:control`, and so does a check, because it pulls and
builds there. The hub runs the update for every running project each night
(`HOSTCONTROL_AUTOUPDATE=0` in a project's `.env` leaves it out). `held` in the output lists new images the nightly run left
out: their update was rolled back before, or they are databases on a production server (the hub setting
"Datenbank-Images in Produktion automatisch aktualisieren" is off by default). The result is `held` only when nothing
else was new. That is not an error; an update a person orders applies them too. An error `no rollback image for
<service> ...` means that this service was left out, because nothing could bring its old image back (the text says why).
Restarting the project changes it over, without that way back: ask a person first.
History: `GET /image-updates?kind=compose&server=web1`.

## Typical workflows

In the workflows, paths are relative to `/api/v1`.

**Overview**: `GET /units` lists the units of all servers in one call. The hub keeps these lists and refreshes
them every minute; the answer is at most `maxAge` seconds old (default 15, `fetchedAt` per server, `maxAge=0`
asks every agent now). Agents that do not answer within 8 s show `units: null` and an `error`. For the current
state of one unit, e.g. after an action, call `getUnit`, which always asks the agent. Unit lists are never paged. To look
at one unit you know by name, call `getUnit` directly: `GET /servers/{server}/units/{kind}/{name}`.

**Restart a unit and wait for it**

```
POST /api/v1/servers/web1/units/dockerweb/shop/restart
Content-Type: application/json

{"confirm": "shop"}            # shop is a production unit; for dev units send no body at all
→ 202 {"id": "3f9c...", "action": "restart", "state": "running", ...}

GET /api/v1/servers/web1/jobs/3f9c...?wait=60
→ 200 {"state": "succeeded", "exitCode": 0, "output": "..."}

GET /api/v1/servers/web1/units/dockerweb/shop      # repeat until healthy
→ 200 {"summary": {"state": "running", "health": "healthy", ...}, ...}
```

**Back up before a risky change**: `getUnit` → pick a free slot (a number 0-9 not in `backups`) →
`POST .../backups/{slot}/save` with `{"overwrite": false}` (`409`: somebody filled the slot meanwhile, take another one) →
wait for the job → `getUnit` shows the slot in `backups`.

**Investigate a problem**: `GET /servers/web1/units/dockerweb/shop` (state, health, containers) →
`GET /servers/web1/units/dockerweb/shop/logs?tail=300` → `GET /audit?server=web1&unit=dockerweb/shop` for recent
changes.

**Add a server** (admin): `POST /servers {"name": "web2", "agentUrl": "https://web2-agent.example.com"}` → run the
returned `installCommand` as root on the host → poll `GET /servers/web2` until `enrolled` is true.

**Give a user a new one-time code** (admin, lost device): `POST /users {"name": "vic"}` without a role. The role of an
existing user does not change this way; asking for another one answers `409`.

## Confirmation

Destructive actions (stop, restart) on production units answer `428 Precondition Required` unless the body
contains the unit name: `{"confirm": "<unit name>"}`. Restoring a backup always needs it. Removing a server needs
`?confirm=<server name>`. Everywhere else the body is optional: send none (no Content-Type needed). Do not add a
confirmation automatically: only when the person you act for has decided to do exactly this. A 428 is the
agent asking that question; take it back to the person.

## Audit log

`GET /audit` lists changes newest first, from the web UI and the API alike. `user` is the person, with the token
name in brackets for API calls (`alice [deploy-bot]`). One call returns the newest 100 entries, up to 500 with `limit`; for
older ones pass the smallest `id` you got as `before=<id>`, until fewer than `limit` come back. Action names:

| Action | Written when |
|---|---|
| `start`, `stop`, `restart`, `backup-save N`, `backup-restore N` | the action was sent to the agent (`success` false: refused) |
| the same with `-done`, e.g. `restart-done`, `backup-save 3-done` | the job has finished; `user` is who started it, `detail` is `job <id>, exit <code>` (or why the result is unknown) |
| `backup-delete N` | a backup was deleted |
| `image-update`, `image-update-done` | an image update was started / has finished; `detail` says `auto` or `manual`, the job and the outcome (user `auto` for the nightly run) |
| `image-takeover`, `image-legacy-on` | the hub switched the host's own `dockerweb-update` off / on again |
| `settings` | an admin changed settings of the hub (detail: keys and new values, secrets by name only) |
| `image-lag-mail`, `update-failure-mail`, `mail-test` | the hub mailed that stages lag behind their image / that automatic updates of the night failed (user `auto`; `success` false: the relay's error) / a test mail from the CLI |
| `compose-update`, `compose-check`, `compose-update-done` | an update or check of a compose project was started / has finished (`detail`: trigger, job, result, changed services, errors) |
| `compose-takeover`, `compose-legacy-on` | the hub switched the compose phase of `docker-housekeeping` off / on again |
| `server-add`, `server-delete`, `server-token`, `server-check`, `server-production`, `server-url`, `dns-create`, `agent-update`, `agent-enroll` | server administration |
| `monitor-settings`, `monitor-test-mail`, `monitor-takeover`, `monitor-legacy-cron` | monitor administration (`monitor-takeover` by user `auto`: the hub took the checks of an older monitoring cron script over and switched it off) |
| `monitor-down`, `monitor-restarted`, `monitor-restart-failed`, `monitor-suspended`, `monitor-recovered`, `monitor-mail-failed` | written by the agent's monitor (user `monitor`), with the time it happened |
| `user-invite`, `user-role`, `user-delete`, `login`, `passkey-add`, `api-token-create`, `api-token-revoke`, ... | users and sign-in |

The `action` filter matches the start of the name: `action=backup-restore` finds restores and their `-done`
entries. The hub follows every job it started itself and writes the `-done` entry a few seconds after its end, whether
anybody polls the job or not. Failed sign-ins and enrollments of callers nobody knows are counted: one entry per address,
action and hour, kept for 90 days.

## Errors

Every error is JSON `{"error": "message"}`, also for a path or method that does not exist. The message names the field or
parameter that is wrong.

| Status | Meaning |
|---|---|
| 400 | invalid input: unknown or missing field, wrong type, value the hub or the agent refuses |
| 401 | token missing, unknown, expired or revoked |
| 403 | scope missing (also `production:control`, see **Permissions**), token limited to other servers, or the action is forbidden (e.g. backup deletion on production) |
| 404 | server, unit, job or user not found (or outside the token's servers) |
| 405 | the path exists, but not with this method |
| 409 | server not enrolled, another job of the unit is running, the backup slot is in use (`overwrite: false`), or a rule like "at least one admin" |
| 415 | the body is not sent as `Content-Type: application/json` |
| 428 | confirmation needed (see above) |
| 429 | rate limit: wait and retry |
| 500 | an error in the hub itself: tell an admin |
| 503 | the agent could not be reached (e.g. it is updating) or failed: retry after a few seconds |

A `502` or `504` with a plain-text or HTML body does not come from the API but from the proxy in front of the hub
(the hub is restarting): retry after a few seconds.

## Rules for automated callers

- Read before you act: `getUnit` shows state and `allowedActions`.
- Never retry a non-idempotent action blindly after a timeout: check the job or the unit first.
- After start or restart, wait for health, not only for the job.
- Treat production units with extra care: back up first, act only on an explicit decision of the person you act
  for, and confirm with the exact unit name only then.
- On `409` because a job is running: wait for that job, then decide again.
- Actions are logged in the audit log with the user and the token name.
- Rate limit: 600 requests per minute per client address.
