# HostControl API

HostControl manages Docker workloads on many servers. Every server runs a HostControl **agent**; this **hub** talks
to the agents and offers this REST API. Everything the web UI can read or do is available here.

- Base URL: `{{BASE}}/api/v1`
- OpenAPI 3.1 description: `{{BASE}}/api/v1/openapi.json` (machine-readable, every operation with its required scope)
- This guide: `{{BASE}}/api/v1/guide.md`
- JSON in and out, property names in camelCase, times in ISO 8601 (UTC).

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

Presets in the UI: **read** = all read scopes of the role, **read/write** = every scope the role allows, or a
custom selection. A token can also be **limited to servers**: other servers then answer 404, and calls that are not
about one server (adding servers, users) are refused.

Missing scope: `403` with a message naming the scope.

## Concepts

- **Server**: a host with an agent, addressed by its **name** (e.g. `web1`) or id. A new server is *not enrolled*
  until its install command ran on the host; unit calls on it answer `409`.
- **Unit**: something that runs on a server, addressed by **kind** and **name**:
  - `dockerweb`: a dockerweb stage (web application with database), has backups.
  - `compose`: a docker compose project.
- **Profile**: dockerweb stages are `dev` or `prd` (production). Production is protected by the agent itself:
  stop, restart and restore need a confirmation, backup deletion is refused.
- **allowedActions** in `getUnit` lists exactly what the agent permits for the unit. Check it before acting.
- **Backups**: ten slots `0`-`9` per dockerweb stage. `save` overwrites the slot, `restore` overwrites the stage.
- **Jobs**: actions run as jobs on the agent. The action answers `202` with a job at once; follow it with
  `GET /servers/{server}/jobs/{id}?wait=30`, which returns as soon as the job has finished (state `succeeded` or
  `failed`, with `exitCode` and `output`). Only one job per unit runs at a time (`409` otherwise).
- **States** of a unit: `running`, `partial` (some containers down), `stopped`, `missing` (no containers).
  `health`: `healthy`, `unhealthy`, `starting` or null.

## Typical workflows

**Overview**: `GET /units` lists the units of all servers in one call (agents that do not answer within 8 s show
`units: null` and an `error`).

**Restart a unit and wait for it**

```
POST /api/v1/servers/web1/units/dockerweb/shop/restart
Content-Type: application/json

{"confirm": "shop"}            # only needed for production units; harmless otherwise
→ 202 {"id": "3f9c...", "state": "running", ...}

GET /api/v1/servers/web1/jobs/3f9c...?wait=60
→ 200 {"state": "succeeded", "exitCode": 0, "output": "..."}
```

**Back up before a risky change**: `getUnit` → pick a free slot (not in `backups`) → `POST .../backups/{slot}/save`
→ wait for the job.

**Investigate a problem**: `getUnit` (state, health, containers) → `getUnitLogs?tail=300` → `listAudit?server=web1`
for recent changes.

**Add a server** (admin): `POST /servers {"name": "web2", "agentUrl": "https://web2-agent.example.com"}` → run the
returned `installCommand` as root on the host → poll `GET /servers/web2` until `enrolled` is true.

## Confirmation

Destructive actions on production units answer `428 Precondition Required` unless the body contains the unit
name: `{"confirm": "<unit name>"}`. Restoring a backup always needs it. Removing a server needs
`?confirm=<server name>`. Do not add a confirmation automatically: only when the person you act for has decided
to do exactly this.

## Errors

Every error is JSON `{"error": "message"}`.

| Status | Meaning |
|---|---|
| 400 | invalid input |
| 401 | token missing, unknown, expired or revoked |
| 403 | scope missing, token limited to other servers, or the agent forbids the action (e.g. production) |
| 404 | server, unit, job or user not found (or outside the token's servers) |
| 409 | server not enrolled, another job of the unit is running, or a rule like "at least one admin" |
| 428 | confirmation needed (see above) |
| 429 | rate limit: wait and retry |
| 502 | the agent could not be reached or answered with an error |

## Rules for automated callers

- Read before you act: `getUnit` shows state and `allowedActions`.
- Never retry a non-idempotent action blindly after a timeout: check the job or the unit first.
- On `409` because a job is running: wait for that job, then decide again.
- Actions are logged in the audit log with the user and the token name.
- Rate limit: 600 requests per minute per client address.
