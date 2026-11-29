# CLAUDE.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

## Project Overview

DICOM Archive is a lightweight, cloud-friendly medical imaging archival system. It accepts DICOM images from modalities via C-STORE, stores them to local or cloud blob storage, indexes metadata in PostgreSQL, and provides a REST API, routing engine, and web management UI.

## Architecture

```
Modality/PACS ──C-STORE──▶ Ingest Agent (Python, :11112)
                                │
                                ▼
                           PostgreSQL ◀── Server (.NET 10, :8080)
                                              │
                                              ▼
                                         Browser / OHIF Viewer
```

- **agent/** — Python DICOM C-STORE SCP. Receives images, validates pixel data, computes SHA-256, stores to blob backend, indexes in Postgres, registers with server, sends 60s heartbeats, notifies routing engine.
- **server-dotnet/** — .NET 10 minimal API server (primary). REST API, WADO-RS, web UI, routing engine with background queue processor (30s interval), C-STORE SCU for forwarding.
- **server/** — Legacy Python FastAPI server (reference only; not deployed).
- **aspire/DicomArchive.AppHost/** — .NET Aspire orchestration (Postgres, server, agent).
- **aspire/DicomArchive.ServiceDefaults/** — Shared Aspire config (OpenTelemetry, health checks, service discovery, Serilog incl. `LOG_PATH` file sink).
- **deploy/windows/** — Production deployment: `build-release.sh` (run on Mac/Linux) builds a zip; PowerShell `Install-`/`Update-`/`Uninstall-DicomArchive.ps1` install it as Windows Services (server via .NET `AddWindowsService`, agent via WinSW). No Docker in production.

## Build & Run

### Production: Windows Services
```bash
deploy/windows/build-release.sh   # -> dist/dicom-archive-<date>-<commit>.zip
```
Copy the zip to the Windows machine; in elevated PowerShell from its `scripts\` folder run
`Install-DicomArchive.ps1 -Role Server|Agent|Both` (first time) or `Update-DicomArchive.ps1`
(`-Rollback` to revert). See `deploy/windows/README.md` and `INSTALL.md`.

Windows layout: code in `C:\Program Files\DicomArchive\{server,agent,venvs}` (replaced by updates,
previous kept as `*.previous`); config/data in `C:\ProgramData\DicomArchive` (never touched by updates):
`server\server.settings.json`, `agents\<instance>\agent.env`, staging, quarantine, logs, `received\`.

PowerShell scripts must stay Windows PowerShell 5.1 compatible and ASCII-only (5.1 reads BOM-less files as ANSI).

### Local development: .NET Aspire
```bash
# Requires .NET 10 SDK, Docker (for the dev Postgres/Azurite/Seq containers only), and the Aspire 17 CLI (dotnet tool install -g aspire.cli)
aspire run --apphost aspire/DicomArchive.AppHost
```

### .NET Server only
```bash
dotnet build DicomArchive.slnx
dotnet run --project server-dotnet/DicomArchive.Server
```

### Tests
```bash
dotnet test tests/DicomArchive.Server.Tests   # HL7 parser, order extraction, order rules
```


## Database

PostgreSQL with idempotent DDL (`CREATE TABLE IF NOT EXISTS`) — no EF Core migrations. Schema is initialized on startup by `SchemaInitializer.cs` (.NET) and `database.py` (Python agent).

**Core tables:** patients, exams, series, instances (DICOM hierarchy).
**Routing tables:** ae_destinations, routing_rules, rule_destinations (join), routing_log.
**Agent registry:** agents (tracks online/offline status via heartbeats).

## Key .NET Server Structure (server-dotnet/DicomArchive.Server/)

- `Program.cs` — DI setup, schema init, endpoint mapping
- `Data/SchemaInitializer.cs` — DDL initialization
- `Services/RouterService.cs` — Rule evaluation, C-STORE SCU sending, OpenTelemetry tracing
- `Services/StorageService.cs` — Blob retrieval (local/S3/Azure)
- `Services/QueueProcessorService.cs` — Background routing queue (IServiceScopeFactory for DI scoping)
- `Endpoints/` — Organized by domain: StudyEndpoints, DestinationEndpoints, RuleEndpoints, AgentEndpoints, InternalEndpoints, WadoEndpoints
- `wwwroot/index.html` — Pre-compiled SPA for management UI

## Key Dependencies

- **fo-dicom** (5.2.2) — DICOM protocol for .NET
- **pynetdicom** / **pydicom** — DICOM protocol for Python agent
- **Aspire.Npgsql.EntityFrameworkCore.PostgreSQL** — DB integration via Aspire
- DbContext registered both as scoped and via `IDbContextFactory` (needed by background services)

## Configuration

Agent configuration via `agent/.env` (see `agent/.env.example`). Key vars:
- `AE_TITLE`, `LISTEN_PORT`, `STORAGE_BACKEND` (local/s3/azure), `DATABASE_URL`, `ROUTER_URL`

.NET server configured via Aspire environment injection and `appsettings.json`, plus an optional site file loaded from `DICOMARCHIVE_SETTINGS` (default on Windows: `%ProgramData%\DicomArchive\server\server.settings.json`); environment variables override it. Config keys are flat (`config["STORAGE_BACKEND"]`). Agent reads `AGENT_ENV_FILE` (else `.env`) and `LOG_PATH` (daily rotating files).

## Storage Backends

Files organized as `YYYYMMDD/{study_uid}/{series_uid}/{instance_uid}.dcm`. Three backends:
- **local** — Filesystem under `LOCAL_STORAGE_PATH`
- **s3** — AWS S3 (boto3 in agent; stub in .NET)
- **azure** — Azure Blob Storage (agent; stub in .NET)

## Multi-Site Support

Multiple agents can share one server/database. Each agent has a unique `AE_TITLE`. Routing rules can target specific agents via `match_receiving_ae`. Server tracks agent status (3-minute offline threshold).

## Testing DICOM Ingest

```bash
# Send test file with DCMTK
storescu -aec ARCHIVE_SCP <host> 11112 /path/to/test.dcm

# Verify
curl http://localhost:8080/api/studies
```

## Operations Guide

See `INSTALL.md` for comprehensive installation, configuration, and operations documentation.
