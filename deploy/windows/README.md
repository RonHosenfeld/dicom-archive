# DICOM Archive on Windows: quick guide

The full guide is `INSTALL.md` in the repository. This file ships inside every release zip.

## Build a release (on your Mac)

```bash
deploy/windows/build-release.sh        # -> dist/dicom-archive-<date>-<commit>.zip
```

Requires the .NET 10 SDK. The zip contains the self-contained server (no .NET needed
on Windows), the agent's Python files, the WinSW service wrapper and these scripts.

## Prerequisites on each Windows machine

- Windows Server 2019 or later (Windows 10/11 also works).
- **Server machine:** PostgreSQL 14+ with an empty database:
  ```sql
  CREATE ROLE dicom LOGIN PASSWORD 'a-long-random-password';
  CREATE DATABASE dicom_archive OWNER dicom;
  ```
- **Agent machines:** Python 3.11+ from python.org, installed with
  **"Install for all users"** and **"Add python.exe to PATH"**. A per-user install
  can't be read by the service. The first install downloads packages from pypi.org.

## First install

Copy the zip to the machine, right-click it, choose **Properties**, tick **Unblock**, then extract it.
In an **elevated** PowerShell (Run as Administrator):

```powershell
cd C:\path\to\dicom-archive-<version>\scripts
Set-ExecutionPolicy -Scope Process Bypass

# Server + agent on this machine (asks for the Postgres password)
.\Install-DicomArchive.ps1 -Role Both

# Server only
.\Install-DicomArchive.ps1 -Role Server

# Agent on another machine. The API key is printed by the server install and
# stored in C:\ProgramData\DicomArchive\server\server.settings.json
.\Install-DicomArchive.ps1 -Role Agent -ServerUrl http://ARCHIVE01:8080 -AgentApiKey <key>

# An extra agent on the same machine: give it its own name, AE title and port
.\Install-DicomArchive.ps1 -Role Agent -InstanceName site2 -AeTitle SITE2_SCP -ListenPort 11113 -AgentApiKey <key>
```

Useful options: `-StoragePath D:\DicomArchive` or `\\nas\dicom` (archive location),
`-HttpPort`, `-DbHost`, `-DbPort`, `-DbName`, `-DbUser`, and `-ServiceAccount DOMAIN\svc-dicom`
(needed for a network share, see below). Run `Get-Help .\Install-DicomArchive.ps1 -Full` for the list.

## Update to a new release

Build a new zip, copy it, unblock it and extract it. Then, elevated:

```powershell
cd C:\path\to\dicom-archive-<new-version>\scripts
Set-ExecutionPolicy -Scope Process Bypass
.\Update-DicomArchive.ps1
```

The script:
1. Updates whatever is installed on this machine (server, agents or both).
2. Keeps the old version as `*.previous`.
3. Checks `/healthz` and that the agents are running. If they aren't, it restores the old version automatically.

Config and data are never touched. Python packages download only when `requirements.txt`
changed. During the restart, which takes under a minute, the agent refuses DICOM sends.
Most modalities queue and retry. Otherwise resend from the modality. Images already
received are safe in the agent's staging folder.

Go back to the previous version: `.\Update-DicomArchive.ps1 -Rollback`. Run it again to roll forward.

## Where things are

| What | Where |
|---|---|
| Code (replaced by updates) | `C:\Program Files\DicomArchive\server`, `agent`, `venvs` |
| Server config | `C:\ProgramData\DicomArchive\server\server.settings.json` |
| Server logs | `C:\ProgramData\DicomArchive\server\logs\` |
| Archive (default) | `C:\ProgramData\DicomArchive\received\` |
| Agent config | `C:\ProgramData\DicomArchive\agents\<instance>\agent.env` |
| Agent logs | `C:\ProgramData\DicomArchive\agents\<instance>\logs\` |
| Agent queue / quarantine | `C:\ProgramData\DicomArchive\agents\<instance>\staging`, `quarantine` |

Services: `DicomArchiveServer`, plus `DicomArchiveAgent` for the default instance or
`DicomArchiveAgent-<instance>` for named ones. Manage them in services.msc or with
`Get-Service DicomArchive*`, `Restart-Service DicomArchiveServer`. After editing a config
file, restart that service.

Follow a log live: `Get-Content C:\ProgramData\DicomArchive\server\logs\*.log -Tail 50 -Wait`

## Archive on a network share

Each service runs as its own virtual account (`NT SERVICE\DicomArchiveServer`) by default.
On the network it appears as the computer account `DOMAIN\<COMPUTERNAME>$`. Either:
- grant that computer account Modify on the share and the folder, or
- install with `-ServiceAccount DOMAIN\svc-dicom -ServiceAccountPassword (Read-Host -AsSecureString)`.
  The account needs the "Log on as a service" right. A gMSA (`DOMAIN\gmsa-dicom$`) needs no password.

The server reports unhealthy (`/healthz`) until it can write to the storage path.

## Uninstall

`.\Uninstall-DicomArchive.ps1` removes the services and firewall rules. Config, logs and
images are kept, and the database is not touched. Add `-AgentInstance site2` to remove one
agent, or `-RemoveProgramFiles` to also delete the code.
