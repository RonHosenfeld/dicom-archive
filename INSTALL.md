# DICOM Archive — Installation & Operations Guide

**Version:** 1.1  
**Repository:** https://github.com/erniemcclaw-fob/dicom-archive

---

## Table of Contents

1. [Overview](#1-overview)
2. [Architecture](#2-architecture)
3. [Prerequisites](#3-prerequisites)
4. [Installation](#4-installation)
5. [Configuration](#5-configuration)
6. [Starting the System](#6-starting-the-system)
7. [First-Time Setup in the Web UI](#7-first-time-setup-in-the-web-ui)
8. [Connecting a Modality](#8-connecting-a-modality)
9. [Configuring Routing Rules](#9-configuring-routing-rules)
10. [Multi-Site Deployments](#10-multi-site-deployments)
11. [Verifying Everything Works](#11-verifying-everything-works)
12. [Cloud Storage (S3 / Azure)](#12-cloud-storage-s3--azure)
13. [Troubleshooting](#13-troubleshooting)
14. [Directory Structure](#14-directory-structure)
15. [Ports Reference](#15-ports-reference)
16. [Updating](#16-updating)

---

## 1. Overview

This system provides a lightweight, cloud-friendly DICOM archive. It accepts images
from any DICOM modality (mammography units, PACS, workstations), stores them as plain
files in local or cloud blob storage, and indexes the metadata in a Postgres database.

Images can then be:
- **Browsed** via the web management UI
- **Retrieved** or downloaded as DICOM files
- **Routed** automatically or manually to one or more destination AE titles

The system is intentionally DICOM-neutral after ingest — images are just files.
DICOM is only used at the network edges (receive from modality, send to destination).

Multiple ingest agents can share a single database and server, enabling multi-site
deployments where each site has its own agent with its own AE title and routing rules.

---

## 2. Architecture

```
┌─────────────────────┐     DICOM C-STORE      ┌─────────────────────────────┐
│   Modality / PACS   │ ──────────────────────► │  Ingest Agent  (port 11112) │
│  (mammography unit, │                         │  • Accepts any SOP class    │
│   workstation, etc) │                         │  • SHA-256 checksums file   │
└─────────────────────┘                         │  • Stores to blob storage   │
                                                │  • Indexes in Postgres      │
                                                │  • Registers with server    │
                                                │  • Sends 60s heartbeats     │
                                                │  • Notifies routing server  │
                                                └──────────────┬──────────────┘
                                                               │
                                                    ┌──────────▼──────────┐
                                                    │      Postgres        │
                                                    │  patients / exams /  │
                                                    │  series / instances  │
                                                    │  agents              │
                                                    │  destinations/rules  │
                                                    │  routing_log         │
                                                    └──────────┬──────────┘
                                                               │
                                                ┌──────────────▼──────────────┐
┌─────────────────────┐     DICOM C-STORE      │  Server  (port 8080)        │
│  Destination AE     │ ◄────────────────────── │  • Web management UI        │
│  (PACS, viewer,     │                         │  • REST + WADO-RS API       │
│   workstation)      │                         │  • Agent registry           │
└─────────────────────┘                         │  • Routing engine           │
                                                │  • 30s queue processor      │
                                                └─────────────────────────────┘
                                                               ▲
                                                               │  Browser
                                                ┌─────────────┴─────────────┐
                                                │     Your Web Browser       │
                                                │  http://<host>:8080        │
                                                └───────────────────────────┘
```

**Three containers run via Docker Compose:**

| Container | Purpose | Port |
|-----------|---------|------|
| `agent` | DICOM SCP — receives images from modalities | 11112 |
| `server` | Web UI, REST API, agent registry, routing engine | 8080 |
| `postgres` | Metadata and configuration database | 5432 (internal) |

---

## 3. Prerequisites

### Required on the host machine

| Software | Version | Notes |
|----------|---------|-------|
| Docker | 24+ | https://docs.docker.com/get-docker/ |
| Docker Compose | v2 (built into Docker) | Run `docker compose version` to check |
| Git | Any | To clone the repository |

> **Windows users:** Use Docker Desktop for Windows with WSL2 backend.  
> **macOS users:** Docker Desktop for Mac works as-is.  
> **Linux users:** Install Docker Engine + the Compose plugin.

### Network requirements

- Port **11112** must be reachable from your modality/PACS network
- Port **8080** must be reachable from browsers that will use the web UI
- The archive host needs outbound internet access only if using cloud storage (S3/Azure)

### Minimum hardware

| Component | Minimum | Recommended |
|-----------|---------|-------------|
| CPU | 2 cores | 4 cores |
| RAM | 4 GB | 8 GB |
| Disk | 50 GB | Size to your expected image volume |

> Mammography images are typically 20–80 MB each uncompressed.
> Plan storage accordingly — 1,000 exams at 4 images each ≈ 320 GB.

---

## 4. Installation

### Step 1 — Clone the repository

```bash
git clone https://github.com/erniemcclaw-fob/dicom-archive.git
cd dicom-archive
```

### Step 2 — Create the agent configuration file

```bash
cp agent/.env.example agent/.env
```

Open `agent/.env` in a text editor. The defaults work for a basic local installation —
you only **must** change things if you're using cloud storage or running multiple agents.
See [Section 5](#5-configuration).

### Step 3 — Create the data directories

```bash
mkdir -p data/received data/staging data/quarantine
# The .NET server runs as a non-root user (uid/gid 1654) and must be able to write the archive
sudo chown 1654:1654 data/received
```

These are mounted into the containers as volumes:

| Directory | Purpose |
|-----------|---------|
| `data/received/` | Stored DICOM files (the archive itself) |
| `data/staging/` | Agent's durable queue: images received but not yet confirmed stored. Must be persistent. |
| `data/quarantine/` | Files that failed validation (for manual review) |

**Using a NAS for the archive:** mount the share on the host (NFS or SMB) and set
`ARCHIVE_STORAGE_PATH` to the mount point, e.g. in a `.env` file next to
`docker-compose.yml`:

```env
ARCHIVE_STORAGE_PATH=/mnt/nas/dicom-archive
```

The share must be writable by uid/gid 1654 (or set `ARCHIVE_UID` / `ARCHIVE_GID` to an
account that can write it — for NFS with `root_squash`, use the share owner's ids).
The server's health check (`/healthz`) writes a probe file to the archive; until it
succeeds the server reports *unhealthy*, the agent is not started, and the server log
says `Archive storage is NOT writable`.

### Step 4 — (Optional) Change the database password

The default database password is `changeme`. For a lab or production environment set
`POSTGRES_PASSWORD` in a `.env` file next to `docker-compose.yml` (it is used by both the
`postgres` and `server` services, so there is only one place to change it):

```env
POSTGRES_PASSWORD=a-long-random-password
AGENT_API_KEY=another-long-random-secret
```

Only the server talks to Postgres; agents have no database access.

---

## 5. Configuration

All agent configuration lives in `agent/.env`.

### Storage backend

The system supports three storage backends. Set `STORAGE_BACKEND` to one of:

#### Local filesystem (default — good for lab use)

```env
STORAGE_BACKEND=local
LOCAL_STORAGE_PATH=./received
```

Files are stored on the host under `data/received/` in a hierarchy:
```
data/received/
  20260309/                          ← study date
    1.2.840.10008.5.1.4.1.1.1.2/    ← study UID
      1.2.840.10008.5.1.4.1.1.1.2.1/ ← series UID
        1.2.3.4.5.dcm                 ← instance UID
```

#### AWS S3

```env
STORAGE_BACKEND=s3
AWS_ACCESS_KEY_ID=AKIAIOSFODNN7EXAMPLE
AWS_SECRET_ACCESS_KEY=wJalrXUtnFEMI/K7MDENG/bPxRfiCYEXAMPLEKEY
AWS_REGION=us-east-1
S3_BUCKET=your-dicom-archive-bucket
```

Create the S3 bucket before starting. Enable versioning for extra protection.

#### Azure Blob Storage

```env
STORAGE_BACKEND=azure
AZURE_STORAGE_CONNECTION_STRING=DefaultEndpointsProtocol=https;AccountName=...
AZURE_CONTAINER=dicom-archive
```

The container will be created automatically if it doesn't exist.

---

### DICOM agent settings

```env
# The AE title this agent presents to the network.
# This is the agent's unique identity — modalities configure this as
# their send destination, and routing rules can filter on it.
# Each agent in a multi-site deployment should have a distinct AE title.
AE_TITLE=ARCHIVE_SCP

# Port to listen for incoming DICOM associations.
# Standard DICOM port is 104, but ports above 1024 don't require root on Linux.
LISTEN_PORT=11112
LISTEN_HOST=0.0.0.0

# URL of the server container.
# Required for auto-routing, agent registration, and heartbeats.
# Leave as-is for Docker Compose — containers communicate by service name.
# Remove or leave blank to run in file-only mode (no routing, no registration).
ROUTER_URL=http://server:8080

# Quarantine folder for files that fail validation
QUARANTINE_PATH=./quarantine

# Max file size accepted (bytes) — 0 = unlimited
MAX_FILE_BYTES=0
```

---

### Ingest & routing reliability settings (.NET server)

| Variable | Default | Purpose |
|---|---|---|
| `MAX_UPLOAD_BYTES` | `10737418240` (10 GiB) | Largest single instance accepted by `/ingest/upload`. Must exceed your largest DBT / multi-frame object. |
| `ROUTING_MAX_ATTEMPTS` | `30` | Attempts before a direct route is marked `dead`. Retries back off 30 s → 1 h, so 30 attempts ≈ 24 h. |
| `ROUTING_SEND_LEASE_MINUTES` | `15` | A route stuck in `sending` longer than this (e.g. after a crash) is re-queued. |
| `REMOTE_STABILITY_SECONDS` | `120` | A study must receive no new instances for this long before it is published to a remote agent. |

**Instance lifecycle:** `pending` (metadata registered) → `uploaded` (bytes stored and
SHA-256 verified by the server) → `stored` (confirmed; routing evaluated).

**Agent staging is the durability boundary.** The agent fsyncs each received object
(`<uid>.dcm` + `<uid>.json`) to `STAGING_PATH` before answering the modality, and only
deletes it once the server confirms it stored. Staging survives agent and server restarts;
the agent re-scans it on startup and every 30 s. Put `STAGING_PATH` on a persistent
volume, and alert on the `staging_backlog` / `staging_oldest_seconds` values reported in
`GET /api/agents`.

**Routing statuses:** `queued` → `sending` → `success`; failures become `failed` (retry
scheduled) and finally `dead`. Use **Resend All Failed** in the UI to retry `failed`
and `dead` routes. Remote routes: `waiting` (study still arriving) → `published` →
`claimed` → `delivered`.

---

### Patient identity (multi-site)

Patients are identified by **PatientID + issuer** (assigning authority), never by
PatientID alone. The issuer comes from the image's `(0010,0021) Issuer of Patient ID`,
or from the agent's `DEFAULT_PATIENT_ID_ISSUER` when the modality does not send one.
Give each site / MRN domain its own issuer so identical MRNs from different hospitals
stay separate.

- Instances with no PatientID are **not** merged: each such study gets its own
  placeholder patient (`patient_id = UNKNOWN`, `id_missing = true`). On upgrade, the old
  shared `UNKNOWN` patient is split automatically, one placeholder per study.
- Birth date and sex are captured. A mismatch for an existing patient, or a study that
  arrives under a different patient than it was first filed under, is recorded in
  `patient_identity_conflicts` and listed at `GET /api/identity-conflicts`
  (resolve with `POST /api/identity-conflicts/{id}/resolve`). The study is never
  silently moved. Prior routing will skip patients with unresolved conflicts.

**Adding an issuer to an existing install:** patients ingested before you set
`DEFAULT_PATIENT_ID_ISSUER` have an empty issuer, so new studies would be filed under a
separate patient. Assign the issuer to the legacy records once, per site, before
restarting the agent with the new setting, for example:

```sql
UPDATE patients p SET issuer = 'SITE_A'
WHERE p.issuer = '' AND NOT p.id_missing
  AND EXISTS (SELECT 1 FROM exams e JOIN series s ON s.exam_id = e.id
              JOIN instances i ON i.series_id = s.id
              WHERE e.patient_id = p.id AND i.receiving_ae = 'SITE_A_AGENT_AE');
```

### Modalities

Each series stores its own modality, and each exam stores `modalities` (every modality
in the study) as well as a primary `modality`. Non-image objects (SR, KO, PR, DOC, OT)
never set the primary modality, so a CAD report that arrives first no longer labels a
mammogram as `SR`. A rule's **Modality** matches the instance's own modality *or* any
modality already in its study, so CAD SRs, key objects and presentation states travel
with an `MG` rule. (An object that arrives before any image of the study is evaluated
against what the study contains at that moment; study-level routing in the prior-routing
phase removes this edge case.)

The agent accepts non-image storage objects (SR, KO, PR, encapsulated PDF/CDA, raw
data, waveforms); only image objects are required to carry pixel data.

---

### Cataloging an existing archive in place (bulk import)

Pre-existing `.dcm` trees — an old PACS export, a NAS full of files that never went
through an agent — can be indexed **without copying them**. The server reads only each
file's DICOM header; the files stay where they are and are served, viewed and routed
from that location. Imports never trigger routing rules.

1. Make the tree visible to the server read-only, under a directory listed in
   `IMPORT_ALLOWED_ROOTS` (Compose default: `/import`). In `docker-compose.yml`:
   ```yaml
   volumes:
     - /mnt/nas/old-pacs:/import/old-pacs:ro
   ```
   The server user (uid 1654) needs read access to the files.
2. Register it as a storage volume:
   ```bash
   curl -X POST http://localhost:8080/api/storage-volumes -H 'Content-Type: application/json' \
        -d '{"name":"OLD_PACS","root_path":"/import/old-pacs","description":"2012-2023 PACS export"}'
   ```
3. Start an import job. `default_issuer` is the patient-ID issuer for files that do not
   carry `(0010,0021)` — use the same value the live agent for that site uses
   (`DEFAULT_PATIENT_ID_ISSUER`) so priors and new exams land on the same patient.
   ```bash
   curl -X POST http://localhost:8080/api/import-jobs -H 'Content-Type: application/json' \
        -d '{"volume":"OLD_PACS","default_issuer":"SITE_A","workers":16}'
   ```
   Optional: `"sub_path":"2019"` to crawl part of the volume, `"compute_sha256":true` to
   hash every file while indexing (reads every byte — much slower on a large archive).
4. Watch progress: `GET /api/import-jobs/{id}` (counts, files/second, current directory).
   `POST /api/import-jobs/{id}/pause`, `/resume`, `/cancel`. A job interrupted by a restart
   resumes automatically about two minutes later.
5. Review what was not indexed: `GET /api/import-jobs/{id}/files?status=failed`
   (`duplicate`, `not_dicom` likewise), and identity conflicts at
   `GET /api/identity-conflicts`.

**Outcomes per file:** `indexed`; `duplicate` (its SOP Instance UID is already archived —
the existing copy is kept and the location is reported); `not_dicom` (no DICOM signature,
or a DICOMDIR); `failed` (unreadable or missing UIDs). Hidden files and symbolic links
are not followed.

**Re-running** a job on the same volume only examines new or changed files (size and
modification time are compared with the previous scan) and retries earlier failures, so
it can be scheduled to pick up files added to the tree later.

**Throughput** is dominated by file-open latency, not file size, because pixel data is
skipped. On local disk the importer measured roughly 2,000–4,600 files/s; on a NAS expect
hundreds to a few thousand files/s depending on latency and `workers` — on the order of
1–10 hours per million files, and the job can be paused during clinical hours.

---

## 6. Starting the System

### Start all services

```bash
docker compose up -d
```

Docker will:
1. Build the agent and server images (first run takes 2–3 minutes)
2. Start Postgres and wait for it to be healthy
3. Start the server, then the agent
4. The agent registers itself with the server automatically on startup

### Check that everything is running

```bash
docker compose ps
```

Expected output:
```
NAME                      STATUS          PORTS
dicom-archive-agent-1     Up              0.0.0.0:11112->11112/tcp
dicom-archive-server-1    Up              0.0.0.0:8080->8080/tcp
dicom-archive-postgres-1  Up (healthy)    0.0.0.0:5432->5432/tcp
```

### Confirm the agent registered

```bash
docker compose logs agent | grep -i "registered"
```

Expected:
```
[INFO] dicom-agent — Registered with server as [ARCHIVE_SCP]
```

### View logs

```bash
# All services
docker compose logs -f

# Just the agent (shows each received image)
docker compose logs -f agent

# Just the server
docker compose logs -f server
```

### Stop the system

```bash
docker compose down
```

> Data is preserved in the `data/` directory and the `pgdata` Docker volume.
> Use `docker compose down -v` only if you want to wipe the database.

---

## 7. First-Time Setup in the Web UI

Open a browser and go to: **http://\<your-host-ip\>:8080**

You should see the DICOM Archive dashboard. On first launch everything will show zeros —
that's normal. Follow these steps in order.

---

### Step 7a — Verify the agent is registered

1. Click **Agents** in the left sidebar
2. You should see your agent listed with a 🟢 **Online** status dot
3. The table shows the agent's AE title, hostname, storage backend, and last heartbeat time

> If the agent shows as **Offline** or doesn't appear at all, check that `ROUTER_URL`
> is set correctly in `agent/.env` and that the server container is running.

> **Orphan warnings:** If any routing rules reference an AE title that has not
> registered, a yellow warning banner will appear on this page identifying them.
> This prevents rules from silently never matching.

---

### Step 7b — Add a Destination AE

A **destination** is a remote DICOM system you want to forward images to
(e.g., a PACS, a workstation, another archive, a viewing system).

1. Click **Destinations** in the left sidebar
2. Click **+ Add Destination**
3. Fill in the form:

   | Field | Description | Example |
   |-------|-------------|---------|
   | Friendly Name | A human-readable label | Main PACS |
   | AE Title | The remote system's DICOM AE title | PACS_SCP |
   | Host / IP | IP address or hostname | 192.168.1.50 |
   | Port | DICOM port on the remote system | 104 |
   | Description | Optional notes | Main departmental PACS |
   | Enabled | Toggle on to allow routing to this destination | ✓ |

4. Click **Save**
5. Click **🔔 Echo** next to the new destination to send a C-ECHO and verify connectivity

> If the echo fails, check:
> - The IP address and port are correct
> - The remote system has the archive's AE title in its allowed callers list
> - No firewall is blocking the connection

---

### Step 7c — Add a Routing Rule

A **routing rule** defines which images should go where, and whether routing happens
automatically or must be triggered manually.

1. Click **Rules** in the left sidebar
2. Click **+ Add Rule**
3. Fill in the form:

   **Destinations** — tick one or more checkboxes. Images matching this rule will be
   sent to *all* selected destinations simultaneously (fan-out). You must select
   at least one.

   **Match Criteria** — all fields are optional. Leaving a field blank means "match
   everything." You can match on:

   | Field | Example | Notes |
   |-------|---------|-------|
   | Modality | `MG` | Mammography. Other common values: `CT`, `MR`, `CR`, `DX` |
   | Sending AE Title | `MAMMO_UNIT` | The AE title of the modality sending the image |
   | Receiving Agent | *(dropdown)* | The agent that accepted the image. Populated from registered agents — see below |
   | Body Part | `BREAST` | As tagged in the DICOM header |

   **Receiving Agent dropdown** — shows all agents that have registered with the server,
   each with a 🟢 online indicator where applicable. Selecting an agent here restricts
   the rule to images received by that specific agent. Leave as **Any agent** to match
   regardless of which agent received the image. This is the primary mechanism for
   per-agent routing in multi-site deployments.

   **Auto-route on receipt** — when this toggle is **on**, matching images are forwarded
   to the selected destinations automatically the moment they are received, with no
   manual action required. This is **off by default** — you must explicitly enable it
   per rule. When **off**, the rule only applies to manual routing from the Studies page.

   **Priority** — if multiple rules match the same image, lower numbers run first.
   Use this to create specific rules (priority 10) that take precedence over general
   catch-all rules (priority 100).

4. Click **Save Rule**

---

### Example rule configurations

**Forward all mammography automatically to PACS:**
- Name: `All MG → Main PACS`
- Destinations: ✓ Main PACS
- Modality: `MG`
- Auto-route on receipt: **ON**
- Priority: `10`

**Mirror everything to a backup archive:**
- Name: `All images → Backup`
- Destinations: ✓ Backup Archive
- *(leave all match fields blank — catches everything)*
- Auto-route on receipt: **ON**
- Priority: `100`

**Fan-out to two destinations simultaneously:**
- Name: `MG → PACS + Backup`
- Destinations: ✓ Main PACS  ✓ Backup Archive
- Modality: `MG`
- Auto-route on receipt: **ON**

---

## 8. Connecting a Modality

On your mammography unit or PACS, add a new DICOM destination (sometimes called
a "DICOM node", "AE", or "store destination") with these settings:

| Setting | Value |
|---------|-------|
| AE Title | `ARCHIVE_SCP` (or whatever you set in `agent/.env`) |
| Host / IP | IP address of the machine running Docker |
| Port | `11112` |

> **Finding your host IP:**
> - Linux/macOS: run `ip addr` or `ifconfig`
> - Windows: run `ipconfig`
> Use the LAN IP (typically 192.168.x.x or 10.x.x.x), not localhost.

### Test from the modality

Most modalities have a built-in DICOM echo/ping button in their network configuration.
Use it to confirm the modality can reach the archive before sending real images.

### Test with a DICOM toolkit (optional)

If you have `dcmtk` installed on any machine on the network:

```bash
# Send a C-ECHO to verify the agent is listening
echoscu -aec ARCHIVE_SCP <archive-host> 11112

# Send a test DICOM file
storescu -aec ARCHIVE_SCP <archive-host> 11112 /path/to/test.dcm
```

---

## 9. Configuring Routing Rules

### How routing works

1. A modality sends an image via DICOM C-STORE to the agent
2. The agent validates, checksums, and stores the image as a file
3. The agent writes metadata to Postgres and notifies the server via `/internal/routed`
4. The server evaluates all enabled rules with **Auto-route on receipt = ON**, matching
   against modality, sending AE title, receiving agent AE title, and body part
5. For each matching rule, one routing log entry is created per selected destination
6. The routing engine sends the image to each destination via C-STORE
7. Results (success/failure/retry) appear in the **Route Log**

If the server is unreachable when an image arrives, the agent logs a warning and
continues storing. The server's background queue processor checks for pending routes
every 30 seconds — nothing is lost.

Failed routes are automatically retried up to 3 times before being marked permanently
failed.

### Manual routing

From the **Studies** page:
1. Find the study you want to route
2. In the **Route to…** dropdown at the end of the row, select a destination
3. Click **▶** to queue all instances of that study for routing

To route individual instances, drill down into a series and use the per-instance
**Route…** dropdown.

### Monitoring routing

Click **Route Log** in the sidebar to see:
- Every routing attempt with timestamp
- Status: `queued` → `sending` → `success` / `failed`
- Which rule triggered the route (or "Manual" for manual routes)
- Number of attempts
- Error message on failure

### Routing prior studies with the current exam

A rule can also send each patient's **prior studies** when a new study arrives — for
example "a new MG exam goes to the reading site together with the 5 most recent prior MG
or breast US exams from the last 10 years". In the rule editor, fill in **Prior studies**:

| Field | Example | Meaning |
|---|---|---|
| Number of priors | `5` | How many of the most recent qualifying studies to send (empty = none) |
| Prior modalities | `MG,US` | A prior must contain one of these (empty = the rule's modality) |
| Look back (years) | `10` | Ignore priors older than this, relative to the new study's date |
| Prior description pattern | `MAMMO\|BREAST` | Regex on the prior's study description — keeps e.g. abdominal ultrasound out |

How it behaves:
- Priors are chosen **once per new study and destination**, the first time the rule
  matches the study. They go to the same destinations as the current exam; direct
  destinations receive them **after** current exams (lower queue priority), remote
  agents receive each prior as a complete study.
- A prior already delivered to that destination within `PRIOR_RESEND_AFTER_DAYS`
  (default 30) is not sent again, so a patient's second exam a week later does not
  resend the same history.
- **Safety:** priors are *not* sent for a patient with no Patient ID, or with unresolved
  identity conflicts (`GET /api/identity-conflicts`). Resolve the conflict, then retry
  the request.
- Priors include studies cataloged by bulk import, so historical archives become
  available as priors once indexed.
- CAD reports, key objects and presentation states that arrive *before* the first
  image of a study are sent along when the rule first matches (catch-up).

See what was sent for each exam, and why anything was not:
`GET /api/prior-requests?study_uid=<uid>` (statuses: `queued`, `satisfied` — everything
was already at the destination, `skipped` — with the reason, `failed`).
`POST /api/prior-requests/{id}/retry` re-runs selection;
`POST /api/studies/{studyUid}/route-priors` with `{"rule_id": n}` sends priors for any
study on demand.

### Sending priors when an HL7 order arrives (before the exam)

The server can receive imaging orders from the RIS or an interface engine and send the
patient's priors **before the exam is acquired**, so they are already at the reading site
when the new images arrive.

**Supported messages:** `ORM^O01`, `OMG^O19`, `OMI^O23` over **MLLP** (TCP, default port
2575) or `POST /api/hl7/messages` (raw message body). Every message is stored before it
is acknowledged. ACK codes: `AA` processed (also for duplicates and message types that
are not handled, e.g. ADT — so an interface engine never stalls), `AE` the message cannot
be used (reason in MSA-3 / ERR), `AR` the archive could not process it — resend.

**Setup**

1. Enable the interface and restrict who may send:
   ```env
   HL7_ENABLED=true
   HL7_ALLOWED_IPS=10.1.2.3            # interface engine / RIS address(es); empty = any
   ```
2. Map the RIS assigning authority (PID-3.4) to the **issuer the archive uses for that
   site** (the agent's `DEFAULT_PATIENT_ID_ISSUER`). Without a match the order is stored
   but no priors are sent — the RIS and the archive must agree on who the patient is.
   ```env
   HL7_ISSUER_MAP=HOSPA=SITE_A,HOSPB=SITE_B
   HL7_DEFAULT_ISSUER=SITE_A           # when PID-3 carries no assigning authority
   ```
3. Tell the server where your RIS puts the accession number (first non-empty wins):
   ```env
   HL7_ACCESSION_FIELDS=IPC-1,OBR-18,ORC-3,OBR-3
   ```
4. Make sure orders resolve to a modality. In order of precedence: `IPC-5` (OMI),
   a procedure-code mapping, `OBR-24` when it holds a DICOM modality, a description
   mapping. Add mappings for your procedure codes:
   ```bash
   curl -X POST http://localhost:8080/api/procedure-map -H 'Content-Type: application/json' \
        -d '{"procedure_code":"MAMSCR","modality":"MG"}'
   curl -X POST http://localhost:8080/api/procedure-map -H 'Content-Type: application/json' \
        -d '{"description_pattern":"ULTRASOUND|\\bUS\\b","modality":"US"}'
   ```
5. In the routing rule, set **Prior studies** and switch on **Also send priors when an
   HL7 order arrives**. For orders, the rule's Modality, Study Description pattern
   (matched against the procedure description) and Referring pattern (ordering provider)
   are evaluated; rules that depend on a sending/receiving AE or body part are not
   applied to orders, because an order has none.

**Timing:** priors are sent at the scheduled time (TQ1-7, OBR-27, ORC-7, OBR-36 or OBR-7)
minus `HL7_PRIOR_LEAD_HOURS` (default 12) — immediately if that time has passed — so an
order booked weeks ahead does not fill a reading site's cache early. Times without a UTC
offset are read in `HL7_TIMEZONE` (IANA name; default: server time zone).

**Order lifecycle:** `NW`/`XO` schedule or reschedule (pending priors move with the new
time); `CA`/`OC`/`DC` cancel and `HD` holds — pending prior requests are cancelled
(priors already sent are not recalled). When the exam arrives with the order's accession
number, the order becomes `completed`, any prior request still waiting is released at
once, and the exam itself is never selected as one of its own priors. Priors already
delivered for the order are not resent for the exam (`PRIOR_RESEND_AFTER_DAYS`).

**Safety:** a birth-date or sex mismatch between the order and the archive's patient is
recorded as an identity conflict and blocks priors until reviewed.

**Monitoring:** `GET /api/orders` (each order with its prior requests and their status),
`GET /api/hl7/messages?status=error` (rejected messages, with reason),
`GET /api/hl7/messages/{id}` (raw message).

---

## 10. Multi-Site Deployments

Multiple ingest agents can connect to a single shared database and server. Each agent
has its own AE title, which becomes its unique identity in the system.

### Setting up a second agent

1. On the second site's machine, clone the repository and create `agent/.env`
2. Set a **distinct** AE title:
   ```env
   AE_TITLE=ARCHIVE_SITE_B
   ```
3. Point the agent at the shared server and give it the shared API key and this
   site's patient-ID issuer (agents never connect to Postgres directly):
   ```env
   SERVER_URL=http://<shared-server-ip>:8080
   AGENT_API_KEY=<same value as on the server>
   DEFAULT_PATIENT_ID_ISSUER=SITE_B
   ```
4. Start only the agent container (not its own Postgres or server):
   ```bash
   docker compose up -d agent
   ```
5. The agent registers automatically. Open the web UI → **Agents** to confirm it appears

### Writing per-agent routing rules

Once multiple agents are registered, the **Receiving Agent** dropdown in the rule modal
lists all known agents. Select an agent to restrict a rule to images received exclusively
by that agent.

**Example — two sites, independent routing:**

| Rule | Receiving Agent | Destinations | Auto-route |
|------|----------------|--------------|------------|
| `Site A → Site A PACS` | ARCHIVE_SITE_A | Site A PACS | ON |
| `Site B → Site B PACS + Central` | ARCHIVE_SITE_B | Site B PACS, Central PACS | ON |
| `All sites → Backup` | *(any)* | Backup Archive | ON |

### Agent identity and uniqueness

- `ae_title` is enforced as **unique** in the `agents` table
- If two agents are intentionally configured with the same AE title (e.g., an
  active-passive HA pair), they share a registry entry and routing rules apply to both —
  which is the correct and expected behavior
- If two agents accidentally share an AE title, the **Agents** page will show only one
  entry with a single `last_seen` timestamp, making the collision visible
- Routing rules whose **Receiving Agent** references an AE title with no registered
  agent are flagged with a ⚠ **orphan warning** on the Agents page — they will never
  match until an agent with that identity connects

---

## 11. Verifying Everything Works

### End-to-end test checklist

- [ ] `docker compose ps` shows all three containers as **Up**
- [ ] Web UI loads at `http://<host>:8080`
- [ ] **Agents** page shows your agent with 🟢 Online status
- [ ] C-ECHO from the web UI to a destination returns success
- [ ] Send a test DICOM file from a modality or `storescu`
- [ ] Agent log shows `✓ Stored <blob-key>`
- [ ] Study appears in the **Studies** page of the web UI
- [ ] If auto-routing is configured: Route Log shows a `success` entry

### Check the agent registered

```bash
docker compose logs agent | grep -i "register"
```

Expected:
```
[INFO] dicom-agent — Registered with server as [ARCHIVE_SCP]
```

### Check the agent received an image

```bash
docker compose logs agent | grep "✓ Uploaded and confirmed"
```

Expected:
```
[INFO] dicom-agent — ✓ Stored 20260309/1.2.3.../1.2.3.4.dcm
```

### Check the database directly (optional)

```bash
# List recent studies
docker compose exec postgres psql -U dicom -d dicom_archive -c \
  "SELECT p.patient_id, e.study_date, e.modality, COUNT(i.id) AS images
   FROM patients p
   JOIN exams e ON e.patient_id = p.id
   JOIN series s ON s.exam_id = e.id
   JOIN instances i ON i.series_id = s.id
   GROUP BY p.patient_id, e.study_date, e.modality
   ORDER BY e.study_date DESC LIMIT 10;"

# List registered agents
docker compose exec postgres psql -U dicom -d dicom_archive -c \
  "SELECT ae_title, host, instances_received, last_seen FROM agents;"

# Check routing log
docker compose exec postgres psql -U dicom -d dicom_archive -c \
  "SELECT rl.status, d.name AS destination, rl.attempts, rl.last_error
   FROM routing_log rl
   JOIN ae_destinations d ON d.id = rl.destination_id
   ORDER BY rl.queued_at DESC LIMIT 10;"
```

---

## 12. Cloud Storage (S3 / Azure)

### AWS S3 setup

1. Create an S3 bucket in the AWS Console (or CLI)
2. Create an IAM user with `s3:PutObject`, `s3:GetObject`, `s3:HeadObject` on the bucket
3. Generate an access key for that user
4. Edit `agent/.env`:

```env
STORAGE_BACKEND=s3
AWS_ACCESS_KEY_ID=<your-key-id>
AWS_SECRET_ACCESS_KEY=<your-secret>
AWS_REGION=us-east-1
S3_BUCKET=your-bucket-name
```

5. Set the same variables in `docker-compose.yml` under the `server` service —
   the server needs blob access for retrieval and routing

### Azure Blob Storage setup

1. Create a Storage Account in the Azure Portal
2. Note the connection string from **Access keys** (under Security + Networking)
3. Edit `agent/.env`:

```env
STORAGE_BACKEND=azure
AZURE_STORAGE_CONNECTION_STRING=DefaultEndpointsProtocol=https;AccountName=...
AZURE_CONTAINER=dicom-archive
```

4. Set the same variables in `docker-compose.yml` under the `server` service

> **Tip:** For Azure, consider setting a lifecycle policy on the container to move
> blobs to Cool or Archive tier after 90 days to reduce storage costs.

---

## 13. Troubleshooting

### Agent won't start

**Symptom:** `docker compose ps` shows agent as `Exited`

```bash
docker compose logs agent
```

Common causes:
- Port 11112 already in use → change `LISTEN_PORT` in `agent/.env` and update
  the port mapping in `docker-compose.yml`
- Postgres not yet healthy → wait 10–15 seconds and retry

---

### Agent not appearing on the Agents page

**Symptom:** Agent starts but doesn't show up in the web UI

```bash
docker compose logs agent | grep -i "register\|router\|warn"
```

Common causes:
- `ROUTER_URL` not set or incorrect in `agent/.env`
- Server container not yet started when agent started → `docker compose restart agent`
- Network issue between agent and server containers

---

### Modality can't connect

**Symptom:** Modality reports "connection refused" or "association rejected"

Checklist:
1. Confirm the archive IP and port are correct on the modality
2. Run `docker compose ps` — is the agent running?
3. Check firewall: `telnet <archive-host> 11112` should connect
4. Check the AE title configured on the modality matches `AE_TITLE` in `agent/.env`
5. Check agent logs: `docker compose logs agent`

---

### Images received but not appearing in the web UI

**Symptom:** Agent log shows `✓ Stored` but Studies page is empty

```bash
docker compose logs server
```

- If server shows a DB connection error, Postgres may have restarted →
  `docker compose restart server`
- Check the `ConnectionStrings__dicom-archive` value / `POSTGRES_PASSWORD` in `docker-compose.yml`
- `docker compose ps` shows the server *unhealthy* → `docker compose logs server | grep -i writable`
  (archive storage permissions; see Step 3)
- Images waiting on the agent: `ls data/staging | wc -l` — they are retried automatically

---

### Routing rules not firing automatically

**Symptom:** Images arrive but Route Log shows no activity

Checklist:
1. **Agents page** — is the agent shown as Online? If not, `ROUTER_URL` is missing or wrong
2. **Rules page** — does the rule have **Auto-route on receipt** toggled ON?
3. **Rules page** — does the rule's Receiving Agent match the agent's AE title?
4. Check for orphan warnings on the Agents page — a rule referencing an unregistered
   AE title will never match
5. Check server logs: `docker compose logs server | grep -i "route\|rule"`

---

### Routing fails

**Symptom:** Route Log shows `failed` status

1. Check the error message in the Route Log
2. Common causes:
   - Destination host/port/AE title is wrong → edit the destination and re-test echo
   - Destination system is offline → retried automatically up to 3 times
   - Destination AE title doesn't accept our calling AE title → check the
     destination system's allowed callers list

---

### Orphaned routing rules warning

**Symptom:** Yellow warning banner on the Agents page

A routing rule has a **Receiving Agent** set to an AE title that has never registered.
The rule will never match in its current state.

Resolution options:
1. Start an agent configured with that AE title — it will register on startup
2. Edit the rule and change the Receiving Agent to a registered agent or **Any agent**
3. Delete the rule if it is no longer needed

---

### Files in quarantine

Images land in `data/quarantine/` when they fail validation. Common reasons:
- Missing required DICOM tags (SOPInstanceUID, StudyInstanceUID, or SeriesInstanceUID)
- No pixel data in the file
- File exceeded `MAX_FILE_BYTES` limit

```bash
# List quarantined files
ls data/quarantine/

# Examine DICOM tags (requires dcmtk)
dcmdump data/quarantine/some-file.dcm | head -50
```

---

### Reset everything and start fresh

> ⚠️ This deletes all stored images and database records.

```bash
docker compose down -v          # stop containers and delete DB volume
rm -rf data/received/*          # delete stored files
rm -rf data/quarantine/*        # delete quarantined files
docker compose up -d            # restart fresh
```

---

## 14. Directory Structure

```
dicom-archive/
├── agent/                      Ingest agent source
│   ├── agent.py                Main DICOM SCP service
│   ├── storage.py              Pluggable blob storage (local/S3/Azure)
│   ├── database.py             Postgres schema + write queries
│   ├── .env                    Your local configuration (not committed to git)
│   ├── .env.example            Configuration template
│   ├── Dockerfile
│   └── requirements.txt
│
├── server-dotnet/              .NET API server, web UI, routing engine (deployed by Compose)
│   └── DicomArchive.Server/
│       ├── Dockerfile          Built from the repo root (needs aspire/ServiceDefaults)
│       └── wwwroot/index.html  Web management UI
│
├── server/                     Legacy Python server (reference only, not deployed)
│   ├── server.py               FastAPI application
│   ├── db.py                   Postgres read/write queries
│   ├── router.py               Routing engine (C-STORE SCU)
│   ├── web/
│   │   └── index.html          Web management UI
│   ├── Dockerfile
│   └── requirements.txt
│
├── data/                       Runtime data (created by you, not in git)
│   ├── received/               Stored DICOM files
│   ├── staging/                Agent queue (received, not yet confirmed stored)
│   └── quarantine/             Failed/rejected files for review
│
├── docker-compose.yml          Orchestration
└── INSTALL.md                  This document
```

---

## 15. Ports Reference

| Port | Protocol | Service | Direction | Notes |
|------|----------|---------|-----------|-------|
| 11112 | TCP | DICOM SCP (agent) | Inbound from modalities | Must be reachable from modality network |
| 8080 | TCP | Web UI + REST API (server) | Inbound from browsers/agents | Restrict to internal network |
| 5432 | TCP | Postgres | Internal only | Not exposed externally by default |

> **Security note:** Port 8080 has no authentication in the current version.
> Restrict access using a firewall rule or reverse proxy (nginx with basic auth)
> if deploying outside a trusted lab network.

---

## 16. Updating

### Manual update (current default)

Pull the latest code and rebuild:

```bash
git pull
docker compose down
docker compose build --no-cache
docker compose up -d
```

The database schema updates automatically on startup — new columns are added
non-destructively and existing data is preserved. Agents re-register automatically
when they restart.

> The agent container will be unavailable for a few seconds during restart.
> Any C-STORE associations attempted during that window will fail at the modality
> and should be retried. Images already stored are unaffected.

---

### Automatic updates with Watchtower (optional, future)

[Watchtower](https://containrrr.dev/watchtower/) monitors running containers and
restarts them automatically when a new image is available in a container registry.
This is useful when agents are deployed at multiple sites and manual SSH + rebuild
on each host becomes impractical.

**Prerequisites:**
- Images must be published to a registry (Docker Hub, GitHub Container Registry, etc.)
  rather than built locally. This requires a CI/CD pipeline (e.g. GitHub Actions)
  that builds and pushes a new image on every code change.

**To enable:** open `docker-compose.yml` and uncomment the `watchtower` service block
at the bottom of the file. The configuration is already written — it just needs
uncommenting:

```yaml
watchtower:
  image: containrrr/watchtower
  restart: unless-stopped
  volumes:
    - /var/run/docker.sock:/var/run/docker.sock
  command: --interval 3600 dicom-archive-agent-1 dicom-archive-server-1
  environment:
    - WATCHTOWER_CLEANUP=true
```

Once enabled, Watchtower checks for new images every hour and restarts the agent
and server containers if updates are found. Postgres is intentionally excluded —
database updates are handled by the application schema migration on startup.

**Update cadence:** the `--interval 3600` value is in seconds (1 hour). Adjust to
taste — `86400` for daily, `300` for every 5 minutes during active development.

---

## Quick Reference Card

```
Start:     docker compose up -d
Stop:      docker compose down
Logs:      docker compose logs -f agent
           docker compose logs -f server
Status:    docker compose ps
Web UI:    http://<host>:8080
DICOM:     <host>:11112  AE: ARCHIVE_SCP

Confirm agent registered:
  docker compose logs agent | grep -i register

Test echo (dcmtk):
  echoscu -aec ARCHIVE_SCP <host> 11112

Send test file (dcmtk):
  storescu -aec ARCHIVE_SCP <host> 11112 test.dcm

DB shell:
  docker compose exec postgres psql -U dicom -d dicom_archive

List registered agents (DB):
  SELECT ae_title, host, instances_received, last_seen FROM agents;

Check routing log (DB):
  SELECT status, attempts, last_error FROM routing_log ORDER BY queued_at DESC LIMIT 10;
```

---

*For questions or issues, refer to the project repository:*  
*https://github.com/erniemcclaw-fob/dicom-archive*
