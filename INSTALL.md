# DICOM Archive — Installation & Operations Guide

**Version:** 2.0 (Windows Services)  
**Repository:** https://github.com/RonHosenfeld/dicom-archive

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


**Two Windows Services, plus your PostgreSQL:**

| Service | Purpose | Port |
|---------|---------|------|
| `DicomArchiveAgent` | DICOM SCP: receives images from modalities | 11112 |
| `DicomArchiveServer` | Web UI, REST API, agent registry, routing engine, Query/Retrieve | 8080 (HL7: 2575, Q/R: 11120) |
| PostgreSQL (yours) | Metadata and configuration database | 5432 |

The server and the agent can share one machine, or agents can run on other Windows
machines (one per site, or several per machine). Agents never talk to Postgres; they
only talk to the server over HTTP.

---

## 3. Prerequisites

### Server machine

| Software | Version | Notes |
|----------|---------|-------|
| Windows Server | 2019 or later | Windows 10/11 also works for labs |
| PostgreSQL | 14+ | Local or on another host. https://www.postgresql.org/download/windows/ |

The server is shipped self-contained; .NET does **not** need to be installed.

### Agent machines (including the server machine if it runs an agent)

| Software | Version | Notes |
|----------|---------|-------|
| Python | 3.11+ | https://www.python.org/downloads/windows/: tick **Install for all users** and **Add python.exe to PATH** |

> A per-user Python install (under `C:\Users\...`) can't be read by the service
> account. The installer detects this and stops.
> The first install downloads the agent's packages from pypi.org, so the machine needs
> internet access at install time and when an update changes `requirements.txt`.

### Build machine (yours)

macOS or Linux with the .NET 10 SDK and `git`, to produce release zips. See
[Section 16](#16-updating).

### Network requirements

- Port **11112** (each agent's `LISTEN_PORT`) must be reachable from your modality/PACS network
- Port **8080** must be reachable from browsers and from agents on other machines
- Port **2575** only if the HL7 order interface is enabled
- Port **11120** only if the DICOM Query/Retrieve service is enabled
- The installer adds Windows Firewall rules for 8080 and each agent port (group *DICOM Archive*)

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

### Step 1 — Build a release zip (on your build machine)

```bash
git clone https://github.com/RonHosenfeld/dicom-archive.git
cd dicom-archive
deploy/windows/build-release.sh
```

This produces `dist/dicom-archive-<date>-<commit>.zip`.

### Step 2 — Create the database (server machine)

In `psql` or pgAdmin, as the `postgres` superuser:

```sql
CREATE ROLE dicom LOGIN PASSWORD 'a-long-random-password';
CREATE DATABASE dicom_archive OWNER dicom;
```

The server creates and upgrades its tables on every start; there are no migration steps.

### Step 3 — Copy and extract the release

Copy the zip to the Windows machine. Right-click it, choose **Properties**, tick
**Unblock** (otherwise Windows blocks the scripts), then extract it, e.g. to
`C:\Install\dicom-archive-<version>`.

### Step 4 — Run the installer

Open **PowerShell as Administrator**:

```powershell
cd C:\Install\dicom-archive-<version>\scripts
Set-ExecutionPolicy -Scope Process Bypass

# Server and agent on this machine (prompts for the Postgres password)
.\Install-DicomArchive.ps1 -Role Both
```

Other layouts:

```powershell
# Server only
.\Install-DicomArchive.ps1 -Role Server

# Archive on another drive or a NAS share
.\Install-DicomArchive.ps1 -Role Both -StoragePath D:\DicomArchive
.\Install-DicomArchive.ps1 -Role Both -StoragePath \\nas01\dicom -ServiceAccount CORP\svc-dicom -ServiceAccountPassword (Read-Host -AsSecureString)

# Postgres elsewhere / non-default names
.\Install-DicomArchive.ps1 -Role Server -DbHost db01 -DbPort 5432 -DbName dicom_archive -DbUser dicom
```

The installer:
1. Copies the code to `C:\Program Files\DicomArchive`.
2. Creates the config files under `C:\ProgramData\DicomArchive`, and generates the agent API key.
3. Registers the Windows Services (automatic start, restart on failure), each running as
   its own low-privilege virtual account.
4. Restricts the config folder to Administrators and the service accounts, because it holds passwords.
5. Opens the firewall ports, starts everything and checks `/healthz`.

At the end it prints the web UI address and the **agent API key**. You need that key for
agents on other machines.

**Archive on a network share:** a virtual service account reaches the network as the
computer account (`DOMAIN\<COMPUTERNAME>$`). Either grant that account Modify on the
share and folder, or install with `-ServiceAccount` (a domain account with the
"Log on as a service" right, or a gMSA ending in `$` with no password). The server's
health check (`/healthz`) writes a probe file to the archive. Until that succeeds,
the server reports *unhealthy* and its log says `Archive storage is NOT writable`.

---

## 5. Configuration

Configuration files are created once by the installer and **never overwritten by
updates**. Restart the service after editing one.

| Component | File | Restart |
|---|---|---|
| Server | `C:\ProgramData\DicomArchive\server\server.settings.json` | `Restart-Service DicomArchiveServer` |
| Agent | `C:\ProgramData\DicomArchive\agents\<instance>\agent.env` | `Restart-Service DicomArchiveAgent` (or `DicomArchiveAgent-<instance>`) |

`server.settings.json` is commented JSON. Write each backslash in a path twice
(`"D:\\DicomArchive"`). All server settings named in this guide (`HL7_ENABLED`,
`ROUTING_MAX_ATTEMPTS`, ...) go in that file as `"NAME": "value"`. Environment variables
with the same name override the file.

### Storage backend

#### Local filesystem or network share (default)

```json
"STORAGE_BACKEND": "local",
"LOCAL_STORAGE_PATH": "C:\\ProgramData\\DicomArchive\\received",
```

Files are stored in a hierarchy:
```
received\
  20260309\                          ← study date
    1.2.840.10008.5.1.4.1.1.1.2\    ← study UID
      1.2.840.10008.5.1.4.1.1.1.2.1\ ← series UID
        1.2.3.4.5.dcm                 ← instance UID
```

#### Azure Blob Storage / AWS S3

See [Section 12](#12-cloud-storage-s3--azure).

### Per-agent storage: archive locations, cache agents, migrations, cloud relay

The settings above define the **default** storage location. On the **Storage** page you can add
more locations and give each agent its own storage policy.

**Locations.** Each location is a NAS share or local folder, or an Azure container. Every location has a **role**:

| Role | Used for |
|------|----------|
| `archive` | Permanent storage. Permanent-archive agents write here. |
| `cache` | Temporary storage for *cache agents*. Exams are purged by retention. |
| `relay` | An Azure container used to stage remote routes ("route through Azure"). |

- **NAS locations** must be inside `STORAGE_ALLOWED_ROOTS` in `server.settings.json`. The server's
  service account needs Modify rights on the share.
- **Azure locations** name a server setting that holds their connection string, for example
  `"ARCHIVE_AZURE": "DefaultEndpointsProtocol=https;AccountName=..."`. Connection strings are
  never stored in the database.
- The server refuses to add a location it cannot write to.
- **Capacity** is optional. Set it as a quota with high/low watermarks. Without a quota, the disk
  size is the limit for NAS locations.
- The default location always follows `STORAGE_BACKEND` / `LOCAL_STORAGE_PATH` / `AZURE_CONTAINER`.

**Agent policy** (Agents or Storage page → edit):

- **Permanent archive.** New exams go to the chosen archive location. Changing the location
  applies to *new* exams immediately. Existing exams move only through a migration.
- **Cache.** Exams are purged after *N* days, or when the cache passes its high watermark (oldest
  first, down to the low watermark). An exam is only purged when it is **safe**:
  - no routes are queued, sending or retrying;
  - no remote route is waiting to be acknowledged;
  - no route is dead;
  - it is not under legal hold;
  - by default, it has been delivered to at least one destination.

  Blocked exams are listed on the Storage page with the reason. Purged exams keep their index
  records and show as *purged*. Downloads and viewers return *410 Gone* for them, and C-FIND no
  longer returns them. Retention runs every `RETENTION_INTERVAL_MINUTES` (default 60), or on
  demand with **Run now**. Use **Preview** to see what would be purged and why. Set
  `RETENTION_ENABLED=false` to stop all automatic purging.
- **Re-sends.** An instance that is already archived is never moved into a cache. If a
  permanent-archive agent re-sends an instance that is in a cache, it is promoted to that agent's
  archive and the cached copy is removed.

**Migrations** (Storage → New migration) copy exams from one location to another:

1. Each copy is checked against the stored SHA-256, then the index is repointed.
2. The source copy is deleted after a grace period (default 60 minutes), so reads in progress can
   finish. Exams under **legal hold** always keep their source copy.
3. A migration can be paused, resumed or cancelled, and resumes after a server restart. A dry run
   shows the size and whether the target has room.

Recommended order:

1. Point the agent at the new location, so new exams already land there.
2. Migrate the old exams.
3. Set the old location to *retired*.

Archived exams can only move to another archive location.

**Route through Azure (cloud relay).** Remote destinations are served by an agent at the remote
site. That agent already polls the server over HTTPS, so no VPN is needed. With the relay enabled,
the bytes no longer cross the server's uplink:

1. The server stages each study in the agent's relay container (`relay/<route>/<instance>.dcm`),
   with destination coercion already applied.
2. The agent downloads the files from Azure with short-lived SAS URLs (2 hours) and checks each
   one's SHA-256.
3. Relay copies are deleted once the agent acknowledges delivery.

Also add a lifecycle rule on the relay container (for example, delete blobs older than 7 days) as
a backstop. The relay location needs an account-key connection string so the server can issue SAS
URLs.

**Legal hold** (study → *Place legal hold*, reason required) stops an exam from ever being purged,
and keeps its source copy during migrations. Every policy change, migration, purge and hold is
recorded in the Storage page's audit trail (exportable as CSV).

---

### DICOM agent settings (`agent.env`)

```env
# The AE title this agent presents to the network.
# This is the agent's unique identity — modalities configure this as
# their send destination, and routing rules can filter on it.
# Each agent in a multi-site deployment should have a distinct AE title.
AE_TITLE=ARCHIVE_SCP

# Port to listen for incoming DICOM associations (104 is the standard DICOM port).
# If you change it, also update the firewall rule.
LISTEN_PORT=11112
LISTEN_HOST=0.0.0.0

# URL of the server, and the shared secret from server.settings.json.
SERVER_URL=http://localhost:8080
AGENT_API_KEY=<same as the server>

# Durable queue and quarantine (forward slashes)
STAGING_PATH=C:/ProgramData/DicomArchive/agents/default/staging
QUARANTINE_PATH=C:/ProgramData/DicomArchive/agents/default/quarantine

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

1. Make the tree readable by the server and allow its location in `server.settings.json`
   (comma-separated):
   ```json
   "IMPORT_ALLOWED_ROOTS": "\\\\nas01\\old-pacs,E:\\Export",
   ```
   The server's service account needs read access to the files (see the network share
   note in [Section 4](#4-installation)). Restart the server.
2. Register it as a storage volume:
   ```powershell
   Invoke-RestMethod -Method Post http://localhost:8080/api/storage-volumes -ContentType 'application/json' `
     -Body '{"name":"OLD_PACS","root_path":"\\\\nas01\\old-pacs","description":"2012-2023 PACS export"}'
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

The installer starts everything, and the services start automatically at boot.

### Check that everything is running

```powershell
Get-Service DicomArchive*
```

Expected:
```
Status   Name               DisplayName
------   ----               -----------
Running  DicomArchiveAgent  DICOM Archive Agent (default)
Running  DicomArchiveServer DICOM Archive Server
```

Server readiness (database reachable and storage writable):

```powershell
Invoke-WebRequest http://localhost:8080/healthz -UseBasicParsing   # StatusCode 200
```

### Confirm the agent registered

```powershell
Select-String -Path C:\ProgramData\DicomArchive\agents\default\logs\agent-*.log -Pattern registered
```

Expected:
```
[INFO] dicom-agent — Registered with server as [ARCHIVE_SCP]
```

### View logs

| Log | Location |
|---|---|
| Server | `C:\ProgramData\DicomArchive\server\logs\DicomArchive.Server-<date>.log` (daily, 30 kept) |
| Agent | `C:\ProgramData\DicomArchive\agents\<instance>\logs\agent-<AE>.log` (daily, 30 kept) |
| Agent startup errors / crashes | `C:\ProgramData\DicomArchive\agents\<instance>\logs\DicomArchiveAgent*.err.log`, `*.wrapper.log` |

```powershell
# Follow the agent log (shows each received image)
Get-Content C:\ProgramData\DicomArchive\agents\default\logs\agent-ARCHIVE_SCP.log -Tail 50 -Wait

# Follow the server log
Get-ChildItem C:\ProgramData\DicomArchive\server\logs | Sort-Object LastWriteTime | Select-Object -Last 1 |
  Get-Content -Tail 50 -Wait
```

Service start/stop/crash events also appear in **Event Viewer → Windows Logs → System**
(source *Service Control Manager*).

### Stop / start the system

```powershell
Stop-Service DicomArchiveAgent*, DicomArchiveServer
Start-Service DicomArchiveServer, DicomArchiveAgent*
```

> Images, config and the database are not affected by stopping services.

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

> If the agent shows as **Offline** or doesn't appear at all, check `SERVER_URL` and
> `AGENT_API_KEY` in the agent's `agent.env` and that `DicomArchiveServer` is running.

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
| AE Title | `ARCHIVE_SCP` (or whatever `AE_TITLE` is in the agent's `agent.env`) |
| Host / IP | IP address of the Windows machine running the agent |
| Port | `11112` |

> **Finding the host IP:** run `ipconfig` on the agent machine.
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

Or, from a development machine, the repository's test toolkit (`tools/README.md`) can send
local folders (optionally anonymized) and realistic synthetic exams, including
mammography with tomosynthesis:

```bash
dicomtestkit send ./exports/case1 --anonymize --to ARCHIVE_SCP@archive-host:11112
dicomtestkit gen --type mg-dbt --scale tiny --to ARCHIVE_SCP@archive-host:11112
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

### Routing topology (visual view)

Click **Topology** in the sidebar for a diagram of how images flow through the archive. It has three columns: **Sources → Rules → Destinations**.

**Sources:**
- Each registered agent.
- **Any agent**, for rules with no receiving AE.
- **HL7 orders**, for rules that send priors when an order arrives.
- A red dashed box for any receiving AE that a rule names but no agent has registered with.

**Destinations:** each destination, plus **Q/R clients** (C-GET) when the Q/R SCP is enabled. A dashed purple line from an agent to a destination means that agent delivers it (remote mode).

**Reading the diagram:**
- The note badge on a box shows how many rules attach to it. Click the badge to open those rules, with their match criteria and notes; you can enable or disable a rule there or edit it. Rule descriptions appear as notes.
- Hover a box to highlight every path through it.
- Click a box to open its details, traffic and recent activity, plus actions: **Edit**, **Echo**, and **New rule from/to here**, which pre-fills the agent or destination.
- Line thickness shows volume over the selected window (15 min, 1 hour or 24 hours). Lines animate while data has moved in the last minute and turn red when mostly failing.
- Destination boxes show the live queue: queued, sending, retrying and dead counts, plus remote studies waiting for their agent. Agent boxes show online status and staging backlog.

**Activity panel:** tails routing results, remote deliveries, C-MOVE and C-GET. Events for the same study are collapsed into one row. Click an event to highlight its path.

**Live refresh:** the page refreshes every 5 seconds while it is open; turn **Live** off to pause.

C-MOVE and C-GET operations are recorded in the `qr_transfer_log` table, one row per operation.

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

All settings below go in `server.settings.json` as `"NAME": "value"`. Restart
`DicomArchiveServer` after changing them, and open the MLLP port in the firewall:

```powershell
New-NetFirewallRule -DisplayName 'DICOM Archive - Server HL7 MLLP (TCP 2575)' -Group 'DICOM Archive' `
  -Direction Inbound -Protocol TCP -LocalPort 2575 -Action Allow
```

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

### Query/Retrieve for viewers and PACS (C-FIND / C-MOVE / C-GET)

The server can answer DICOM queries and retrieves, so a viewer or another PACS can search
the archive and pull studies without the web UI.

```env
QR_ENABLED=true
QR_AE_TITLE=ARCHIVE_QR          # the called AE title clients must use
QR_LISTEN_PORT=11120
QR_ALLOWED_CALLING_AES=          # e.g. VIEWER1,READING_PACS; empty = any
QR_MAX_RESULTS=500               # C-FIND matches returned per query
```

Open the port like the HL7 one:

```powershell
New-NetFirewallRule -DisplayName 'DICOM Archive - Server Query/Retrieve (TCP 11120)' -Group 'DICOM Archive' `
  -Direction Inbound -Protocol TCP -LocalPort 11120 -Action Allow
```

- **C-FIND:** Patient Root and Study Root, PATIENT / STUDY / SERIES / IMAGE levels.
  Wildcards (`*`, `?`) and date ranges work; names, descriptions and physicians match
  case-insensitively. `ModalitiesInStudy` and the *Number of … Related …* counts are
  computed. Only fully stored instances are visible.
- **C-MOVE:** the destination AE title must be an **enabled, direct-mode Destination**
  (Destinations page); anything else is refused with *Move Destination unknown*
  (A801). The destination's coercion settings apply. Sub-operations use `QR_AE_TITLE`
  as the calling AE.
- **C-GET:** images are returned on the same association; the client must propose the
  storage SOP classes it wants (`getscu` and most viewers do).
- SOP Class UIDs are indexed for images received since this version; IMAGE-level
  results for older images leave SOP Class UID empty.

Quick test from any machine with the test toolkit (see `tools/README.md`) or dcmtk:

```bash
dicomtestkit find --to ARCHIVE_QR@archive-host:11120 --patient-id 12345
findscu -S -aec ARCHIVE_QR archive-host 11120 -k QueryRetrieveLevel=STUDY -k PatientID=12345 -k StudyInstanceUID
```

---

## 10. Multi-Site Deployments

Multiple ingest agents can connect to a single shared database and server. Each agent
has its own AE title, which becomes its unique identity in the system.

### Setting up a second agent

**On another machine** (install Python first; see [Section 3](#3-prerequisites)):

1. Copy and extract the **same release** that the server runs.
2. In an elevated PowerShell, from its `scripts` folder:
   ```powershell
   .\Install-DicomArchive.ps1 -Role Agent -ServerUrl http://<server-host>:8080 `
       -AgentApiKey <AGENT_API_KEY from the server's server.settings.json> -AeTitle ARCHIVE_SITE_B
   ```
3. Set this site's patient-ID issuer in
   `C:\ProgramData\DicomArchive\agents\default\agent.env`, then
   `Restart-Service DicomArchiveAgent`:
   ```env
   DEFAULT_PATIENT_ID_ISSUER=SITE_B
   ```

**On the same machine** as an existing agent, give the new one its own instance name,
AE title and port:

```powershell
.\Install-DicomArchive.ps1 -Role Agent -InstanceName siteb -AeTitle ARCHIVE_SITE_B -ListenPort 11113 -AgentApiKey <key>
```

It runs as service `DicomArchiveAgent-siteb` with its own config, queue and logs under
`C:\ProgramData\DicomArchive\agents\siteb\`.

The agent registers automatically. Open the web UI → **Agents** to confirm it appears.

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

- [ ] `Get-Service DicomArchive*` shows every service **Running**
- [ ] `http://localhost:8080/healthz` returns 200
- [ ] Web UI loads at `http://<host>:8080`
- [ ] **Agents** page shows your agent with 🟢 Online status
- [ ] C-ECHO from the web UI to a destination returns success
- [ ] Send a test DICOM file from a modality or `storescu`
- [ ] Agent log shows `✓ Uploaded and confirmed`
- [ ] Study appears in the **Studies** page of the web UI
- [ ] If auto-routing is configured: Route Log shows a `success` entry

### Check the agent registered

```powershell
Select-String -Path C:\ProgramData\DicomArchive\agents\*\logs\agent-*.log -Pattern register
```

### Check the agent received an image

```powershell
Select-String -Path C:\ProgramData\DicomArchive\agents\*\logs\agent-*.log -Pattern 'Uploaded and confirmed' |
  Select-Object -Last 5
```

### Check the database directly (optional)

`psql` is in PostgreSQL's `bin` folder, e.g. `C:\Program Files\PostgreSQL\16\bin`.

```powershell
psql -U dicom -d dicom_archive
```

```sql
-- List recent studies
SELECT p.patient_id, e.study_date, e.modality, COUNT(i.id) AS images
FROM patients p
JOIN exams e ON e.patient_id = p.id
JOIN series s ON s.exam_id = e.id
JOIN instances i ON i.series_id = s.id
GROUP BY p.patient_id, e.study_date, e.modality
ORDER BY e.study_date DESC LIMIT 10;

-- List registered agents
SELECT ae_title, host, instances_received, last_seen FROM agents;

-- Check routing log
SELECT rl.status, d.name AS destination, rl.attempts, rl.last_error
FROM routing_log rl
JOIN ae_destinations d ON d.id = rl.destination_id
ORDER BY rl.queued_at DESC LIMIT 10;
```

---

## 12. Cloud Storage (S3 / Azure)

Only the server holds storage credentials; agents upload through the server. Cloud
settings go in `server.settings.json`.

### Azure Blob Storage setup

1. Create a Storage Account in the Azure Portal
2. Note the connection string from **Access keys** (under Security + Networking)
3. Edit `server.settings.json`:

```json
"STORAGE_BACKEND": "azure",
"AZURE_STORAGE_CONNECTION_STRING": "DefaultEndpointsProtocol=https;AccountName=...",
"AZURE_CONTAINER": "dicom-archive",
```

4. `Restart-Service DicomArchiveServer`

> **Tip:** For Azure, consider setting a lifecycle policy on the container to move
> blobs to Cool or Archive tier after 90 days to reduce storage costs.

### AWS S3

The .NET server's S3 backend is not implemented yet (`S3_BUCKET`, `AWS_REGION` are
reserved). Use local/network storage or Azure.

---

## 13. Troubleshooting

### A service won't start

```powershell
Get-Service DicomArchive*
Get-EventLog -LogName System -Source 'Service Control Manager' -Newest 20 | Where-Object Message -like '*DICOM*'
```

**Server:** read the newest file in `C:\ProgramData\DicomArchive\server\logs\`. Common causes:
- Postgres unreachable or wrong password → check `ConnectionStrings` in `server.settings.json`
- Invalid JSON in `server.settings.json` (a single `\` in a path must be `\\`)
- Port 8080 in use → change `Urls` in `server.settings.json` and the firewall rule

**Agent:** read `agent-*.log` and `DicomArchiveAgent*.err.log` in the instance's `logs` folder.
Common causes:
- Port 11112 already in use (`Get-NetTCPConnection -LocalPort 11112`) → change `LISTEN_PORT`
  in `agent.env` and add a firewall rule for the new port
- Python environment missing (e.g. after a failed update) → re-run `Update-DicomArchive.ps1`

---

### Agent not appearing on the Agents page

**Symptom:** Agent starts but doesn't show up in the web UI

```powershell
Select-String -Path C:\ProgramData\DicomArchive\agents\*\logs\agent-*.log -Pattern 'register|server|warn'
```

Common causes:
- `SERVER_URL` wrong in `agent.env`, or `AGENT_API_KEY` doesn't match the server's
- The agent machine can't reach the server: `Test-NetConnection <server-host> -Port 8080`
- Server not running → `Start-Service DicomArchiveServer`, then `Restart-Service DicomArchiveAgent`

---

### Modality can't connect

**Symptom:** Modality reports "connection refused" or "association rejected"

Checklist:
1. Confirm the archive IP and port are correct on the modality
2. `Get-Service DicomArchiveAgent*` — is the agent running?
3. Check the firewall from another machine: `Test-NetConnection <archive-host> -Port 11112`
4. Check the AE title configured on the modality matches `AE_TITLE` in `agent.env`
5. Check the agent log

---

### Images received but not appearing in the web UI

**Symptom:** Agent log shows images received but Studies page is empty

- Server log shows a DB connection error → check Postgres is running, then
  `Restart-Service DicomArchiveServer`
- `/healthz` not 200 → search the server log for `writable` (archive storage permissions;
  see [Step 4](#step-4--run-the-installer))
- Images waiting on the agent:
  `(Get-ChildItem C:\ProgramData\DicomArchive\agents\default\staging -Filter *.dcm).Count`
  — they are retried automatically

---

### Routing rules not firing automatically

**Symptom:** Images arrive but Route Log shows no activity

Checklist:
1. **Agents page** — is the agent shown as Online? If not, see above
2. **Rules page** — does the rule have **Auto-route on receipt** toggled ON?
3. **Rules page** — does the rule's Receiving Agent match the agent's AE title?
4. Check for orphan warnings on the Agents page — a rule referencing an unregistered
   AE title will never match
5. Search the server log for `route` / `rule`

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

Images land in the agent's `quarantine` folder
(`C:\ProgramData\DicomArchive\agents\<instance>\quarantine`) when they fail validation.
Common reasons:
- Missing required DICOM tags (SOPInstanceUID, StudyInstanceUID, or SeriesInstanceUID)
- No pixel data in an image object
- File exceeded `MAX_FILE_BYTES` limit

```powershell
Get-ChildItem C:\ProgramData\DicomArchive\agents\default\quarantine
# Examine DICOM tags (requires dcmtk)
dcmdump C:\ProgramData\DicomArchive\agents\default\quarantine\some-file.dcm | Select-Object -First 50
```

---

### Reset everything and start fresh

> ⚠️ This deletes all stored images and database records.

```powershell
Stop-Service DicomArchiveAgent*, DicomArchiveServer
psql -U postgres -c "DROP DATABASE dicom_archive;" -c "CREATE DATABASE dicom_archive OWNER dicom;"
Remove-Item C:\ProgramData\DicomArchive\received\* -Recurse -Force
Remove-Item C:\ProgramData\DicomArchive\agents\*\staging\*, C:\ProgramData\DicomArchive\agents\*\quarantine\* -Recurse -Force
Start-Service DicomArchiveServer, DicomArchiveAgent*
```

---

## 14. Directory Structure

### On a Windows machine

```
C:\Program Files\DicomArchive\        Code — replaced by every update
├── server\                           Self-contained .NET server (DicomArchive.Server.exe, wwwroot\)
├── server.previous\                  Version before the last update (for rollback)
├── agent\                            Agent Python files + WinSW service wrapper
├── agent.previous\
└── venvs\<hash>\                     Python environment, one per requirements.txt version

C:\ProgramData\DicomArchive\          Config + data — never touched by updates
├── server\
│   ├── server.settings.json          Server configuration (contains secrets)
│   └── logs\
├── received\                         Archive (default LOCAL_STORAGE_PATH)
└── agents\<instance>\                One folder per agent instance ("default" unless named)
    ├── agent.env                     Agent configuration (contains the API key)
    ├── DicomArchiveAgent*.exe/.xml   Service wrapper (regenerated by updates)
    ├── staging\                      Durable queue: received, not yet confirmed stored
    ├── quarantine\                   Failed/rejected files for review
    └── logs\
```

### Repository

```
dicom-archive/
├── agent/                      Ingest agent source (Python)
├── server-dotnet/              .NET API server, web UI, routing engine
│   └── DicomArchive.Server/
│       └── wwwroot/index.html  Web management UI
├── server/                     Legacy Python server (reference only, not deployed)
├── aspire/                     .NET Aspire local development environment
├── deploy/windows/
│   ├── build-release.sh        Builds the Windows release zip
│   ├── scripts/                Install / Update / Uninstall PowerShell scripts
│   └── templates/              Config file and service wrapper templates
├── tests/                      Server and test-toolkit unit tests
├── tools/DicomTestKit/         Test toolkit: send/generate/scenarios/test PACS/query-retrieve (dev only)
└── INSTALL.md                  This document
```

---

## 15. Ports Reference

| Port | Protocol | Service | Direction | Notes |
|------|----------|---------|-----------|-------|
| 11112 | TCP | DICOM SCP (agent) | Inbound from modalities | One port per agent instance (`LISTEN_PORT`) |
| 8080 | TCP | Web UI + REST API (server) | Inbound from browsers/agents | Restrict to internal network (`Urls`) |
| 2575 | TCP | HL7 MLLP (server) | Inbound from RIS / interface engine | Only when `HL7_ENABLED`; firewall rule added manually |
| 11120 | TCP | DICOM Query/Retrieve (server) | Inbound from viewers / PACS | Only when `QR_ENABLED`; firewall rule added manually |
| 5432 | TCP | Postgres | Server → Postgres | Keep closed to everything except the server |

> **Security note:** Port 8080 has no authentication in the current version.
> Restrict access with Windows Firewall (e.g. edit the *DICOM Archive* rule's remote
> addresses) or a reverse proxy if deploying outside a trusted network.

---

## 16. Updating

Updates are a zip you build and copy; nothing on the Windows machine needs git, .NET
or Docker.

1. **Build** on your build machine:
   ```bash
   git pull
   deploy/windows/build-release.sh          # dist/dicom-archive-<date>-<commit>.zip
   ```
2. **Copy** the zip to each machine (server first, then agent machines). Unblock and
   extract it as in [Step 3](#step-3--copy-and-extract-the-release).
3. **Run** in an elevated PowerShell:
   ```powershell
   cd C:\Install\dicom-archive-<new-version>\scripts
   Set-ExecutionPolicy -Scope Process Bypass
   .\Update-DicomArchive.ps1
   ```

The update script:
- updates whatever is installed on that machine: the server, every agent instance, or both
- prepares the Python environment **before** stopping anything, and downloads packages
  only when `requirements.txt` changed
- stops the services, keeps the current code as `*.previous`, installs the new code
- starts the services and checks the server's `/healthz` and that each agent is running.
  If anything fails, it **automatically restores the previous version**
- never touches `C:\ProgramData\DicomArchive` (config, logs, queue, archive)

The database schema updates automatically when the server starts. New columns and
tables are added without touching existing data.

**Roll back** to the version before the last update:
```powershell
.\Update-DicomArchive.ps1 -Rollback      # run again to roll forward
```

**Which version is installed?**
```powershell
Get-Content 'C:\Program Files\DicomArchive\server\VERSION', 'C:\Program Files\DicomArchive\agent\VERSION'
```

> During the restart, which takes under a minute, the agent refuses DICOM sends. Most
> modalities queue and retry; otherwise resend. Images already received are safe in
> the agent's staging folder and are uploaded when it starts again.

> **Database rollback:** schema changes only add columns and tables, so an older server
> runs against a newer database. Back up Postgres before major updates
> (`pg_dump -U dicom -Fc dicom_archive > dicom_archive.dump`).

---

## Quick Reference Card

```
Status:    Get-Service DicomArchive*
Health:    Invoke-WebRequest http://localhost:8080/healthz -UseBasicParsing
Restart:   Restart-Service DicomArchiveServer
           Restart-Service DicomArchiveAgent
Logs:      C:\ProgramData\DicomArchive\server\logs\
           C:\ProgramData\DicomArchive\agents\<instance>\logs\
Config:    C:\ProgramData\DicomArchive\server\server.settings.json
           C:\ProgramData\DicomArchive\agents\<instance>\agent.env
Web UI:    http://<host>:8080
DICOM:     <host>:11112  AE: ARCHIVE_SCP

Update (from the extracted new release's scripts folder, elevated):
  .\Update-DicomArchive.ps1
  .\Update-DicomArchive.ps1 -Rollback

Follow agent log:
  Get-Content C:\ProgramData\DicomArchive\agents\default\logs\agent-ARCHIVE_SCP.log -Tail 50 -Wait

Test echo (dcmtk):
  echoscu -aec ARCHIVE_SCP <host> 11112

Send test file (dcmtk):
  storescu -aec ARCHIVE_SCP <host> 11112 test.dcm

DB shell:
  psql -U dicom -d dicom_archive
```

---

*For questions or issues, refer to the project repository:*  
*https://github.com/RonHosenfeld/dicom-archive*
