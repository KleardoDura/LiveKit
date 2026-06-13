# Visitation recording — Option C (track egress + deferred compositing)

A complete, self-hosted implementation of the cheap-hardware recording strategy:

- Calls run on LiveKit (light — the SFU just forwards streams).
- Each participant is recorded **raw** via track/participant egress (no Chrome,
  no transcoding) into a `raw-tracks` bucket — costs almost nothing live.
- A **compositing worker** combines the raw tracks into one side-by-side mp4,
  driven by a **priority queue**:
  - normal-priority jobs (enqueued when a call ends) are the nightly backlog,
  - high-priority jobs ("composite now" button) jump the queue.
- Final mp4s land in a `recordings` bucket; admins get short-lived pre-signed
  URLs for playback. Every access is audit-logged.

This trades immediacy (combined file ready minutes later, not instantly) for an
order-of-magnitude smaller hardware bill at 70 concurrent rooms.

---

## Repo layout

```
visitation-recording/
├─ Communication/     .NET 8 module — the application code:
│                       HTTP API + LiveKit webhooks + in-process compositor.
│                       Build/run details: Communication/ (Dockerfile, src/).
└─ Infrastructure/    Ops/deploy: docker-compose.yaml, config/ (livekit + egress),
                        db/ (SQL Server schema), .env, render-config.sh.
```

Two concerns, two folders: **`Communication/`** is what you edit when changing
app behavior; **`Infrastructure/`** is what you touch to deploy/operate the stack.
Run all `docker compose` / `render-config.sh` commands **from `Infrastructure/`**
(the compose build context points at `../Communication`).

---

## Components

| Service       | Role |
|---------------|------|
| livekit       | SFU — the live calls |
| egress        | track/participant egress — records raw per-participant files |
| redis         | coordination between livekit and egress |
| minio         | S3-compatible storage (`raw-tracks` + `recordings` buckets) |
| sql server    | metadata: visits, raw_track, composite_job queue, recordings, audit (your existing SQL Server 2022 `db-ievp`, `kleardo_ievp` db) |
| db-init       | one-shot: applies `Infrastructure/db/schema.sqlserver.sql` (tables + seed) via sqlcmd |
| communication | **.NET 8 module** (`Communication/`): token minting, webhooks, composite-now API, playback URLs — AND the in-process compositing engine (ffmpeg, N slots, priority queue). Replaces the former Node `backend` + `worker`. Toggle the compositor with `RUN_COMPOSITOR`. |

---

## Setup

All commands below run from the `Infrastructure/` folder:

```bash
cd Infrastructure
```

### 1. Configure

```bash
cp .env.example .env
# edit .env (LAN / dev values — for internet-facing prod, see "Production deployment"):
#   - set NODE_IP / LIVEKIT_WS_URL to your VM's private IP
#   - generate a secret:  openssl rand -hex 32   -> LIVEKIT_API_SECRET
#   - set strong DB_PASSWORD and MINIO_PASSWORD
#   - point DB_HOST/DB_PORT/DB_USER/DB_NAME at your SQL Server
```

### 2. Render the LiveKit/Egress configs from .env

```bash
chmod +x render-config.sh
./render-config.sh
```

### 3. Bring it up

```bash
docker compose up -d --build
docker compose logs -f          # watch everything start
```

Look for: `buckets-ready`, livekit `starting LiveKit server` with your nodeIP,
egress connected to redis, communication `connected to SQL Server` then
`Communication module starting (compositor: on, N slots)`.

(First run only — apply the DB schema once before/after this:
`docker compose --profile init run --rm db-init`, watch for `db-init-done`.)

> **Database**: metadata lives in your **existing SQL Server 2022 container**
> (`db-ievp`), in the `kleardo_ievp` database. It is *not* managed by this compose
> project — `docker compose up/down` here never creates, restarts, or drops it.
> Services reach it at `DB_HOST/DB_PORT/DB_USER/DB_PASSWORD/DB_NAME` from `.env`.
>
> Apply the schema **once** (idempotent — safe to re-run, never drops data):
> ```bash
> docker compose --profile init run --rm db-init
> # or, directly:
> sqlcmd -S 10.0.20.15,1433 -U sa -P 'i3vp2026!' -C -i db/schema.sqlserver.sql
> ```
>
> Thereafter, deploying code changes only touches your service — the DB is left
> alone:
> ```bash
> docker compose up -d --build communication
> ```

---

## Production deployment

A repeatable checklist for running the stack on a production server. Run every
command from the `Infrastructure/` folder.

### 0. Prerequisites
- Linux server with **Docker Engine + Compose v2**.
- Your **SQL Server** (`db-ievp`) reachable from the server at `DB_HOST:DB_PORT`.
  It is external to this compose project and is never created/dropped by it.
- A **public IP** for the server (and ideally a DNS name) — LiveKit WebRTC media
  needs a publicly routable address.
- `ffmpeg` is **not** required on the host — it's baked into the `communication`
  image.

### 1. Configure `.env` for the internet (not LAN)
Edit `Infrastructure/.env`:
- **`NODE_IP` = the server's PUBLIC IP** (not `10.0.20.15`). LiveKit advertises
  this to clients for WebRTC; with a private IP, signaling connects but media
  never flows from outside the LAN. (Alternative: set `use_external_ip: true` in
  `config/livekit.yaml`.)
- **`LIVEKIT_WS_URL`** = what clients use to reach signaling:
  `wss://<your-domain>` (recommended, behind a TLS reverse proxy) or
  `ws://<public-ip>:7000` (direct; not allowed by iOS/Android in production).
- **`LIVEKIT_API_KEY` / `LIVEKIT_API_SECRET`** = fresh, non-default values
  (`openssl rand -hex 32` for the secret). `render-config.sh` copies them into
  `livekit.yaml` + `egress.yaml`.
- **`DB_*`** = your SQL Server credentials.
- **`MINIO_USER` / `MINIO_PASSWORD`** = strong, non-default.
- **`RUN_COMPOSITOR` / `WORKER_SLOTS`** = per your hardware (see *Tuning*).

### 2. Render the LiveKit/Egress configs
```bash
./render-config.sh        # regenerates config/livekit.yaml + config/egress.yaml from .env
```
Re-run this whenever `.env` changes.

### 3. Apply the database schema (once)
```bash
docker compose --profile init run --rm db-init     # idempotent; never drops data
```
Skip on later deploys unless the schema actually changed.

### 4. Open the firewall (inbound to the server)

| Port | Proto | For |
|------|-------|-----|
| 7001 | TCP | Communication API (the mobile/web app calls this) |
| 7000 | TCP | LiveKit signaling WebSocket *(omit if using a 443 TLS proxy)* |
| 7881 | TCP | WebRTC ICE/TCP fallback (UDP-blocked networks) |
| 7882 | UDP | WebRTC media (the actual audio/video) |

Each port uses **one** protocol — no need to open the others. **Keep CLOSED to
the internet:** `1433` (SQL Server), Redis, `7002`/`7003` (MinIO API + console).

> **Recommended for production:** put a TLS reverse proxy (Caddy/Nginx) on
> **443** that terminates HTTPS and routes the API + LiveKit signaling, then set
> `LIVEKIT_WS_URL=wss://<domain>`. Public surface collapses to
> **443/TCP + 7882/UDP + 7881/TCP**, and mobile TLS requirements are satisfied.

### 5. Build & start
```bash
docker compose up -d --build
docker compose logs -f
```

#### Building behind a TLS-inspecting proxy / corporate firewall (e.g. Fortinet)
If `docker compose build` fails at `dotnet restore` with:
```
error NU1301: Unable to load the service index for source https://api.nuget.org/v3/index.json
```
your network is **intercepting HTTPS and re-signing it with a corporate root CA**
(FortiGate SSL inspection, Zscaler, Palo Alto, etc.). The host trusts that CA, but
the fresh build container does not, so NuGet's certificate fails validation. (Tell
it apart from a plain network block: `docker run --rm curlimages/curl -sSI
https://api.nuget.org/v3/index.json` reports
`SSL certificate ... unable to get local issuer certificate` rather than a timeout.)

**Fix — make the build image trust your CA.** The Dockerfile already installs any
`*.crt` placed in `Communication/certs/` (`COPY certs/ /usr/local/share/ca-certificates/`
+ `update-ca-certificates`). So:

```bash
# 1. obtain your corporate root CA (already trusted by the host); commonly:
ls /usr/local/share/ca-certificates/
# 2. drop it INTO the build context as a .crt (PEM) — it must live under
#    Communication/ (COPY can't read absolute/host paths outside the context):
mkdir -p Communication/certs
cp /path/to/Fortinet_CA_SSL.cer Communication/certs/Fortinet_CA_SSL.crt
head -1 Communication/certs/Fortinet_CA_SSL.crt   # must be: -----BEGIN CERTIFICATE-----
#    if it's DER instead of PEM:
#    openssl x509 -inform der -in /path/to/Fortinet_CA_SSL.cer -out Communication/certs/Fortinet_CA_SSL.crt
# 3. rebuild
cd Infrastructure && docker compose build communication && docker compose up -d
```

Notes:
- The file **must** end in `.crt` and be PEM — `update-ca-certificates` ignores other extensions/formats.
- It **must** sit inside `Communication/certs/` — Docker `COPY` only reads from the build context, never from `/home/...` or other absolute host paths.
- `certs/` is git-ignored except a placeholder, so the CA isn't committed; keep a copy on each build host.
- Verify the CA is the right one (prints `HTTP/2 200`):
  `docker run --rm -v "$PWD/Communication/certs":/c:ro curlimages/curl --cacert /c/Fortinet_CA_SSL.crt -sSI https://api.nuget.org/v3/index.json`

### 6. Verify
- `docker compose ps` — `redis`, `minio`, `livekit`, `egress`, `communication`
  all `Up`; `db-init` (if run) `Exited (0)`.
- `docker compose logs communication` → `connected to SQL Server` then
  `Communication module starting (compositor: on, N slots)`.
- `curl http://localhost:7001/health` → `{"ok":true}`.
- Swagger reachable at `http://<host>:7001/swagger`.
- **Real call test from a device over the internet** — confirm signaling
  connects *and* you get two-way audio/video (proves the media ports + public
  `NODE_IP` are correct).

### 7. Deploying new app code (the common case)
```bash
git pull
docker compose up -d --build communication
```
Only the `communication` container rebuilds and restarts. LiveKit, MinIO, Redis,
and the external SQL Server are untouched (no data loss, no schema change).
Roll back by checking out the previous commit and rebuilding the same way.

### 8. Operations
- **Logs:** `docker compose logs -f <service>`.
- **Recordings on disk:** host path `/opt/ievp/minio-data` — include it in backups.
- **Database backups:** the DB is external — use your existing SQL Server backup
  routine (this compose never touches it).
- **Restart one service:** `docker compose restart communication`.
- **Stop everything (DB safe):** `docker compose down` — removes only this
  project's containers; `db-ievp`, `/opt/ievp/minio-data`, and the DB stay.

> Before going live, also work through **Security / compliance notes** below
> (real auth, secrets manager, TLS, retention, audit).

---

## How a recording flows end to end

1. **Schedule a visit** — insert a `visit` row with a unique `room_name`
   (your scheduling UI does this; see `Infrastructure/db/schema.sqlserver.sql`).

2. **Visitor joins** — the app calls `POST /api/visits/:id/token`. The
   Communication module runs authorization (2FA, authorized-list, time window —
   currently stubbed), then mints a token scoped to that room. The app connects
   to LiveKit with it.

3. **Recording starts automatically** — LiveKit fires a `participant_joined`
   webhook; the module starts **participant egress** for that identity, writing
   their raw audio+video to `raw-tracks/<room>/<identity>-<time>.mp4`, and inserts
   a `raw_track` row.

4. **Call ends** — LiveKit fires `room_finished`; the module marks the visit
   ended and enqueues a **normal-priority** composite job.

5. **Compositing** — the in-process compositor claims the job (priority order),
   downloads the raw tracks, runs ffmpeg to produce one side-by-side mp4 in
   `recordings`, writes a `recording` row, marks the job done.

6. **Playback** — admin calls `GET /api/visits/:id/playback`; the module returns
   a 5-minute pre-signed URL and logs an audit event.

7. **Composite now** — staff call `POST /api/visits/:id/composite-now`; the module
   raises that visit's job to **high priority** (or returns the cached recording
   instantly if already done).

---

## The "nightly" part — there's no cron needed

Normal-priority jobs simply sit in the queue. The compositor has N slots that
continuously pull the highest-priority queued job. During the day, slots mostly
serve high-priority "composite now" requests; overnight, with no urgent jobs and
no calls competing for CPU, the slots chew through the normal-priority backlog.

If you prefer to *hold* normal jobs until night explicitly (so daytime CPU is
reserved entirely for live calls), add one rule to the claim query:

```sql
-- only take normal-priority jobs during the night window (SQL Server)
AND (priority < 100 OR DATEPART(hour, SYSUTCDATETIME()) >= 22 OR DATEPART(hour, SYSUTCDATETIME()) < 6)
```

That keeps "composite now" (priority 10) working 24/7 while deferring the bulk
backlog (priority 100) to 22:00–06:00.

---

## Tuning for 70 rooms

- **WORKER_SLOTS** is your throughput knob. Each slot composites ~1 hour of
  video in ~20–30 min on ~4 cores. On a 16-core compositing box, 3–4 slots is
  reasonable. The whole point of Option C is you size this for *throughput over
  the night*, not for 70 simultaneous jobs.
- **RUN_COMPOSITOR** toggles the in-process worker. Set it `false` to deploy the
  same image as API-only, and run a second copy (with it `true`) as a dedicated
  compositing box if one host isn't enough.
- **Encoder preset/crf** via `FFMPEG_PRESET`/`FFMPEG_CRF` env (default
  `veryfast`/`26`) trades speed vs file size. `veryfast` keeps composites quick;
  raise crf for smaller files.
- **Raw track cleanup**: after a successful composite you can delete the raw
  files to reclaim space. Add a delete step in `ProcessJobAsync`
  (`Communication/.../Compositing/CompositorWorker.cs`) once you're confident in
  the pipeline (left out here so you can verify outputs first).

---

## Security / compliance notes (do before production)

- Put real auth on every `/api/*` route (the token route especially) — 2FA,
  role checks, and the authorized-list validation are stubbed as comments.
- Move secrets out of .env into a real secrets manager.
- Terminate TLS in front of the communication service and use `wss://` for
  LiveKit (the generator-based setup with Caddy does this).
- Set `retain_until` on recordings and add a retention sweeper per your legal
  framework.
- The audit_event table logs playback/composite/download — wire every sensitive
  action through it.
