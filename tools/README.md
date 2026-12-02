# DicomTestKit — DICOM test tools

`tools/DicomTestKit` is a .NET (fo-dicom) toolkit for exercising the archive. It has a CLI and a local
web page, and does six things:

| | |
|---|---|
| **Send** | Local `.dcm` files, folders (recursive), `.zip` archives and DICOMDIR media, optionally re-identified (anonymous, or put onto a test patient) |
| **Generate** | Realistic synthetic exams: mammography with tomosynthesis (standard DBT, Hologic-style, projections), CT, MR, CR/DX, breast US, at realistic sizes |
| **Scenarios** | Patients with exam histories (priors + current), HL7 orders and identity edge cases, to test routing and prior selection |
| **Receive** | A test PACS (Storage + Query/Retrieve SCP) that stores, indexes and previews what arrives |
| **Query / Retrieve** | C-FIND / C-MOVE / C-GET against the archive's Q/R service or any PACS |
| **Library** | Real de-identified studies from The Cancer Imaging Archive (TCIA), cached locally and always re-identified when sent |

All data is synthetic or already de-identified. Generated objects carry `PatientIdentityRemoved=YES` and
`InstitutionName=SYNTHETIC TEST SITE`.

---

## Running it

Requires the .NET 10 SDK.

```bash
# from the repository root
dotnet run --project tools/DicomTestKit/DicomTestKit -- <command> [options]

# or build once and use the binary
dotnet build tools/DicomTestKit/DicomTestKit
alias dtk=tools/DicomTestKit/DicomTestKit/bin/Debug/net10.0/dicomtestkit
dtk --help
dtk gen --help
```

Under Aspire (`aspire run --apphost aspire/DicomArchive.AppHost`) the web UI starts automatically at
**http://localhost:8090**. The three test PACS (`test-pacs-1..3`) also run on this toolkit.

### Targets

Commands take `--to <name>` or `--to AE@host:port`. The built-in names match the Aspire environment:

| Name | AE title | Port | |
|------|----------|------|--|
| `archive` | `ARCHIVE_SCP` | 11112 | primary ingest agent (default `--to` for sending) |
| `archive-qr` | `ARCHIVE_QR` | 11120 | the server's Query/Retrieve SCP (default for `find`/`move`/`get`) |
| `remote-1..3` | `REMOTE_AGENT_n` | 11113-11115 | remote agents |
| `test-pacs-1..3` | `TEST_PACS_n` | 10104-10106 | test PACS (HTTP feed on 18081-18083) |

To add your own targets, copy `tools/DicomTestKit/dicomtestkit.example.json` to `./dicomtestkit.json` or
`~/.dicomtestkit/config.json`. That file also sets the calling AE, the local receive AE/port and the
HL7 MLLP address. Run `dtk targets --echo` to C-ECHO every target.

---

## Web UI

```bash
dtk ui --open          # http://127.0.0.1:8090
```

The page has a tab for each task:

- **Generate**
- **Scenarios**: preview the plan, or edit the scenario JSON
- **Send files**: scan first, then send
- **Query / Retrieve**: find, then C-MOVE, C-GET, or "retrieve here"
- **Receive**: live study list, thumbnails, and a frame-by-frame viewer for DBT
- **Library**
- **Jobs**: a log dock follows the running job

The UI runs an embedded receive PACS (`DTK_SCP` on 11199, files under `~/.dicomtestkit/received`). Add it
as a Destination in the archive to watch routed images arrive.

The UI binds to 127.0.0.1 by default. It can read local folders and has no login, so think before
using `--host 0.0.0.0`.

---

## Sending local files

```bash
dtk send ~/Downloads/case1                       # folder, recursive
dtk send study.zip other/DICOMDIR --dry-run      # list studies only
dtk send ./exports --anonymize                   # fake patient(s), new UIDs/accessions, dates shifted
dtk send ./exports --as-patient-id SYN0000042 --first-date -3y   # becomes priors of a test patient
dtk send ./big-folder -p 8 -q --to lab-pacs      # 8 parallel associations, failures only
```

**How sending works**

- Studies are split across parallel associations.
- Presentation contexts are negotiated from each file's own SOP class and transfer syntax.
- Pixel data streams from disk.
- The summary shows the C-STORE status counts and throughput.

**Re-identification** (`--anonymize` / `--as-patient-id`):

- **UIDs:** remapped consistently across the whole send. SOP *class* UIDs are kept.
- **Dates:** each original patient keeps the intervals between their studies. Use `--first-date` to choose
  where the earliest study lands.
- **Identity:** each original patient gets a new fake patient, and accession numbers are replaced.
- **Names and PHI:** person names are replaced and common PHI attributes are removed.
- **Private tags:** dropped unless `--keep-private` (needed to keep Hologic private tomo data).
- **Burned-in text:** pixel text cannot be removed; files flagged `BurnedInAnnotation=YES` are reported.
- **Repeatable:** use `--seed` to get the same UIDs and identities on a re-send.
- **To disk:** `--out DIR` writes the re-identified copies instead of sending them.

---

## Generating exams

```bash
dtk gen                                          # one DBT screening exam (~2 GB) to `archive`
dtk gen --type mg-dbt --scale tiny               # same structure, ~10 MB (fast smoke test)
dtk gen --type mg-dbt --vendor Hologic --hologic-private --projections
dtk gen --type ct-chest -n 5 -p 2                # five CT chests, two at a time
dtk gen --type mg-2d --patient-id SYN0000042 --date -1y
dtk gen --type mg-dbt --out ./generated          # write files instead of sending
dtk preview ./generated/.../file.dcm --frame 30  # PNG of one frame (no viewer needed)
```

| `--type` | Contents (full scale) | Size |
|----------|----------------------|------|
| `mg-2d` | 4 views (RCC, LCC, RMLO, LMLO), Digital Mammography For Presentation, 4096×3328, 12-bit | ~105 MB |
| `mg-dbt` | per view: FFDM + **Breast Tomosynthesis** (enhanced multi-frame, 1 mm slices, ~40-75 frames, 2457×1996) + synthesized 2D; `--projections` adds Breast Projection X-Ray (15 frames, ±7.5°) | ~2.4 GB, ~2.8 GB with projections |
| `mg-diag` | one side: CC, MLO, ML, spot compression, magnification | ~130 MB |
| `us-breast` | 8 × 8-bit breast ultrasound frames with a cyst, matching the work-up side | ~4 MB |
| `ct-chest` | 250 axial slices, 1.25 mm, 512×512, HU | ~130 MB |
| `mr-brain` | T1, T2, FLAIR axial series, 24 slices each | ~9 MB |
| `cr-chest` / `dx-chest` | PA + lateral | ~20-30 MB |

**Options**

- `--scale half` or `--scale tiny` shrink the image sizes (and frame counts for tiny).
- `--pattern smpte|gradient|random` replaces the phantom with calibration patterns.
- `--compress rle` sends RLE Lossless.

**Phantoms.** Breasts are procedural:

- compressed outline and skin line;
- pectoral muscle on MLO;
- 1/f^β parenchymal texture with ducts converging on the nipple;
- optional masses and calcification clusters;
- correct laterality, `PatientOrientation`, `ViewCodeSequence` and exposure attributes.

The anatomy is seeded from the patient ID, so a patient's priors show the *same breasts*. `--new-finding`
adds a lesion to the side that later gets the diagnostic work-up.

**Hologic-style flavor** (`--vendor Hologic`) gives you:

- Hologic manufacturer and model tags;
- Hologic series naming ("L CC Tomosynthesis Reconstruction", "C-View");
- with `--hologic-private`, tomo carried as Secondary Capture with frames in a private `HOLOGIC, Inc.`
  sequence, as older Hologic software sends it.

It approximates the real layout for routing and viewer testing. It is not a byte-exact copy of any
vendor's objects.

Generation is streamed: frames are rendered while they are being sent, so a 550 MB DBT object never sits
in memory whole.

---

## Scenarios: priors and the current exam

```bash
dtk scenario --list
dtk scenario mammo-history --patient-id SYN0000042 --dry-run          # show the plan
dtk scenario mammo-history --patient-id SYN0000042 --send priors      # priors first...
dtk scenario mammo-history --patient-id SYN0000042 --send current --order   # ...then HL7 order + current
dtk scenario mammo-callback -n 10 --scale tiny --manifest run.json
dtk scenario hologic-history --identity-variants
dtk scenario mammo-history --library-priors cmmd                      # real 2D priors from the library
dtk scenario mammo-history --export > my-scenario.json                # start your own
```

The built-in scenarios:

| Scenario | Timeline (`*` = current exam) |
|----------|-------------------------------|
| `mammo-history` | -4y 2D screening, -3y DBT, -2y diagnostic MG + US (new finding), -1y DBT, today DBT* |
| `mammo-callback` | -2y DBT, -1y DBT, -3w DBT with new finding, today diagnostic callback* |
| `hologic-history` | Hologic private-tomo priors, then standard DBT with projections* |
| `chest-history` | CR, CT, DX priors; today CT* |
| `mixed-history` | MR brain, MG, CR, CT priors; today DBT* (tests modality and description filters) |

**Exam ordering and repeatability**

- Exams are sent oldest first. A delay between them is available with `--delay`.
- The same `--patient-id` (plus `--seed`) reproduces the same patient, accessions and UIDs.
- You can therefore send priors now and the current exam later, as in the example above.

**Orders and identity cases**

- `--order` sends an `ORM^O01` (MLLP, `--hl7 host:port`) for the current exam before its images.
  The archive needs `HL7_ENABLED=true`, which the Aspire AppHost sets.
- `--identity-variants` adds two extra patients: the same ID under another issuer (a different patient),
  and the same ID and issuer with a different name and birth date (should raise an identity conflict).

**Manifest.** `--manifest` writes JSON listing every patient, accession, Study UID and whether it was sent.

**Custom scenarios** are JSON. Each exam takes `offset` (`-2y`, `-6m`, `today`, `2024-05-01`) and `type`.
Optional per-exam fields:

- `current`
- `newFinding`
- `vendor`
- `projections`
- `hologicPrivate`
- `noFfdm`
- `description`
- `minuteOfDay`
- `source` (`"library:cmmd"` uses a cached real study)

### End-to-end prior-routing check (Aspire)

1. In the web UI (localhost:8080), add a destination `TEST_PACS_1` at `localhost:10104`.
2. Add an MG rule to that destination: auto-route **on**, priors **2**, prior modalities **MG**, and
   send priors when an HL7 order arrives.
3. Run:
   ```bash
   dtk scenario mammo-history --patient-id SYN0000042 --send priors --to archive
   dtk scenario mammo-history --patient-id SYN0000042 --send current --order --to archive
   ```
4. Check the results:
   - `curl localhost:8080/api/prior-requests` should show the two newest MG priors selected and the US
     prior skipped.
   - `test-pacs-1` should receive those priors plus the current exam. Watch its feed with
     `curl localhost:18081/studies`, or in the server UI's Test PACS panel.

---

## Receiving: the test PACS

```bash
dtk pacs --ae MY_PACS --port 11117 --store-dir ./received     # stores + answers Q/R
dtk pacs --ae SINK --port 11118 --http-port 0                 # log-only, no HTTP
```

**What it accepts and answers**

- Every storage SOP class and transfer syntax.
- C-ECHO.
- With `--store-dir`: C-FIND (Patient/Study Root, all levels), C-MOVE and C-GET.

**C-MOVE destinations**

- every configured target, by AE title;
- `--move-dest AE@host:port` (repeatable);
- `MOVE_DESTINATIONS=AE@host:port,...`.

**Environment variables** `AE_TITLE`, `LISTEN_PORT`, `HTTP_PORT` and `STORE_DIR` work as with the old
Python test PACS. The HTTP API is unchanged too, plus a new `/studies` endpoint:

- `GET /status`
- `GET /received?since_seq=N`
- `GET /studies` (new)
- `POST /clear`

The archive server's `/api/test-pacs` endpoints proxy this API.

---

## Query / Retrieve

```bash
dtk find --patient-id SYN0000042                               # study level, against archive-qr
dtk find --name 'Moreau*' -m MG --date -3y-                    # wildcards, modality, "since 3 years ago"
dtk find --level series --study 2.25.123...
dtk find --level image --study 2.25.123... --json
dtk find --to lab-pacs -k PatientSex=F -k PatientAge           # any key / extra return keys
dtk move --patient-id SYN0000042 --accession A2611... --dest TEST_PACS_1
dtk get  --patient-id SYN0000042 -o ./retrieved                # C-GET
dtk get  --study 2.25.123... --via-move                        # C-MOVE to a temporary local SCP
```

**Choosing what to retrieve.** `move` and `get` retrieve every match of the same filters `find` uses, or
the studies named with `--study`.

**Stores after the final response.** `get` reports any C-STORE sub-operation that arrives after the final
C-GET response, which is useful when testing third-party PACS.

**The archive's Q/R service**

- Turned on with `QR_ENABLED=true` (`ARCHIVE_QR`, port 11120); see `INSTALL.md`.
- C-MOVE destinations must be enabled, direct-mode Destinations.

---

## Library: real public studies

```bash
dtk library list
dtk library fetch cmmd --studies 4                  # 2D FFDM, CC BY 4.0
dtk library fetch duke-dbt --accept-license         # real Hologic DBT; CC BY-NC 4.0 (non-commercial)
dtk library fetch lidc-ct
dtk send $(dtk library path cmmd) --anonymize --to archive
```

**Source and licenses.** Studies come from TCIA's public NBIA API (no account needed) into
`~/.dicomtestkit/library/<id>`. `library list` records each collection's license and citation; check
them before use.

**How downloads are handled**

- Each download is extracted into a fresh temp folder.
- Every file is parsed with fo-dicom and re-saved under UID-derived names.
- Library studies are always re-identified when sent, including through scenarios.

---

## Tests

```bash
dotnet test tests/DicomTestKit.Tests        # generators, re-identification, matching, send/find/move/get round trip
dotnet test tests/DicomArchive.Server.Tests # includes Q/R matching and toolkit HL7 interop
```
