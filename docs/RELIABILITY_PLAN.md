# Storage & Routing Reliability Plan

Goal: make the archive safe to run at 35 TB+ on NAS-attached storage, able to
catalog pre-existing `.dcm` files in place, and able to route current exams
together with rules-based priors (triggered by image receipt or by an HL7 order).

## Where data can be lost today (pre-plan)

```
Modality ──C-STORE──▶ agent handle_store ──▶ staging ──▶ /ingest/prepare ─▶ /ingest/upload ─▶ /ingest/confirm ─▶ router
                         ▲ "success" returned here — everything to the right must be durable and verified
```

| # | Finding | Status |
|---|---------|--------|
| 1 | Kestrel 30 MB default body limit rejects DBT / large MG uploads | **Fixed — Phase 1** |
| 2 | Agent upload queue was in-memory only; files abandoned after 3 retries or an agent restart | **Fixed — Phase 1** |
| 3 | Server never hashed the bytes it stored (confirm compared agent hash to agent hash) | **Fixed — Phase 1** |
| 4 | Agent re-encoded datasets and dropped the 128-byte preamble (non-Part-10 files) | **Fixed — Phase 1** |
| 5 | Blob written directly to final path (partial files on crash) | **Fixed — Phase 1** |
| 6 | Direct routes dead after 3 attempts ~30 s apart; `sending` rows orphaned after crash | **Fixed — Phase 2** |
| 7 | Remote routes published on the *first* instance → partial studies delivered | **Fixed — Phase 2** |
| 8 | WADO / download buffer whole files in memory (≈3× object size) | **Fixed — Phase 4** |
| 9 | Patient identity = PatientID only (no issuer); `UNKNOWN` bucket merges patients | **Fixed — Phase 3** |
| 10 | `exams.modality` taken from first instance only | **Fixed — Phase 3** |
| 12 | Agent quarantined every non-image object (CAD SR, KO, PR) as "No PixelData" | **Fixed — Phase 3** |
| 13 | `docker-compose.yml` deployed the legacy Python server | **Fixed — Phase 3** |
| 11 | Queue claim not safe across multiple server instances | **Fixed — Phase 2** |

## Phases

### Phase 1 — Ingest durability ✅
- Upload endpoint limit configurable via `MAX_UPLOAD_BYTES` (default 10 GiB).
- `StorageService.StoreFromStreamAsync` hashes while streaming, writes `.partial`,
  fsyncs, verifies size + SHA-256 against `/prepare`, then atomically renames.
- Instance lifecycle `pending → uploaded → stored`; confirm requires a verified upload
  and is idempotent (no double routing on retried confirms).
- `/prepare` short-circuits identical re-sends (`already_stored`).
- Agent stores the exact received bytes (`event.encoded_dataset()`), fsyncs a
  `.dcm` + `.json` sidecar before answering the modality, rebuilds its queue from
  staging on startup, sweeps every 30 s with exponential backoff and no retry cap,
  and reports backlog in heartbeats (`agents.staging_backlog`, `staging_oldest_seconds`).

### Phase 2 — Routing reliability ✅
- Exponential backoff with `next_attempt_at`; terminal `dead` status after a
  configurable attempt budget (default spans ~24 h) instead of 3 tries in 90 s.
- Reset `sending` rows older than a lease timeout.
- Claim queue rows with `FOR UPDATE SKIP LOCKED` (multi-instance safe).
- Remote routes wait for study stability (no new instances for N seconds) and
  are de-duplicated by a partial unique index.
- Replace fire-and-forget `Task.Run` on scoped services with a singleton queue signal.

### Phase 3 — Identity & metadata ✅
- Issuer of Patient ID on `patients`; stop merging `UNKNOWN`.
- `exams.modalities TEXT[]` (union of all instance modalities).
- `exams(patient_id, study_date DESC)` index.
- `patient_identity_conflicts` (DOB / sex mismatch, study claimed by two patients) with
  `GET /api/identity-conflicts`; prior routing must exclude unresolved patients.
- Agent accepts non-image storage objects; Compose deploys the .NET server.
- Known edge: an object arriving before any image of its study is matched against the
  study as it exists then — removed by study-level routing in Phase 6.

### Phase 4 — Streaming retrieval ✅
- Downloads and WADO-RS stream from storage: local Part 10 files are served by the host
  directly (sendfile, HTTP Range); everything else is streamed with constant memory.
  Measured on a 1 GB object: old code 3.75 GB server RSS / 10.2 s for one WADO request;
  new code 281 MB RSS for three concurrent requests in 1.6 s.
- Legacy blobs written without the Part 10 preamble are served with it added on the fly.
- Router and DICOM header viewer read the stored file in place (no NAS → temp copy);
  fo-dicom reads pixel data on demand during C-STORE.
- Agent download endpoint no longer leaks a temp file per instance; the agent's pull
  engine sends from the file instead of decoding it into memory, and cleans its temp dirs.

### Phase 5 — In-place catalog of existing files ✅
- Read-only **storage volumes** (`storage_volumes`, restricted to `IMPORT_ALLOWED_ROOTS`);
  imported instances use `volume://NAME/relative/path` blob keys, resolved by
  `StorageService`, so download, WADO, header view and routing work unchanged.
- `ImportService`: walker → N header parsers (`FileReadOption.SkipLargeTags`) → batch
  writer (binary COPY into a temp table, set-based upserts with the Phase 3 identity,
  modality and conflict rules). Routing is never evaluated for imports.
- `import_files` records every file's outcome (indexed / duplicate / not_dicom / failed)
  and is the checkpoint for pause/resume, crash recovery and incremental re-scans.
- Verified on synthetic archives of 3.5k, 35k and 59k files: exact outcome accounting
  through pause, resume and SIGKILL of the server; ~2,000–4,600 files/s on local disk.
- Not yet: a periodic fixity job that hashes / re-verifies instances with `sha256 IS NULL`;
  detection of files deleted from a volume after import.

### Phase 6 — Prior routing rules ✅
- Rule settings `prior_count`, `prior_modalities`, `prior_max_age_years`,
  `prior_description_pattern` (API + rule editor UI, validated on save).
- `study_rule_matches`: the first time a rule × destination matches a study, (1) companion
  objects (SR/KO/PR/DOC/OT) that arrived before the first image are caught up, and
  (2) a `prior_route_requests` row is created. All routing decisions for an instance run in
  one transaction, serialised per study with an advisory lock.
- `PriorRoutingService` (driven by the queue processor) selects the N most recent
  qualifying priors and enqueues them — direct: per-instance at priority 200 (current
  exams are 100 and are always sent first); remote: one published study route per prior.
  Priors delivered within `PRIOR_RESEND_AFTER_DAYS` are not resent. Every selection is
  recorded in `prior_route_items`.
- Safety: no priors for patients without a PatientID or with unresolved identity conflicts.
- Verified: new MG (+ CAD SR sent first) → 5 MG/US priors to a direct PACS and a remote
  agent (24/24 instances each, no duplicates, currents before priors); exclusions by count,
  modality, look-back and description; resend window; conflict skip → resolve → retry;
  missing-ID skip; manual trigger; imported history used as priors.
- Found and fixed while testing: EF retrying execution strategy rejected user transactions
  (now wrapped in the strategy), and parallel confirms of one study could queue a
  companion object twice (now serialised per study).

### Phase 7 — HL7 order-triggered priors ✅
- Own dependency-free HL7 v2 parser (`Services/Hl7/Hl7Message.cs`): delimiters from MSH,
  repetitions, components, sub-components, escapes, any segment terminator, DTM with or
  without offsets, ACK builder. Covered by the new `tests/DicomArchive.Server.Tests`
  (48 unit tests, incl. order extraction and order-status / modality rules).
- `OrderMessageReader`: ORM^O01 / OMG^O19 / OMI^O23; MR identifier and assigning-authority
  → issuer mapping; configurable accession field precedence; scheduled-time fallbacks.
- `MllpListenerService` (opt-in, sender allow-list, never stops the host on bind errors,
  IPv4 fallback) and `POST /api/hl7/messages`; every message stored before it is ACKed;
  duplicates by sending facility + control ID.
- `Hl7OrderService`: orders table and lifecycle (NW/XO/CA/HD/SC…), procedure → modality
  map, identity check (DOB/sex conflicts block priors), prior requests with `not_before`
  = scheduled − lead; cancel/reschedule move or cancel pending requests; arrival of the
  exam completes the order, releases waiting requests and excludes the exam itself.
- Verified over MLLP: order → 5 priors at a direct PACS and a remote agent before any image;
  exam arrival sends only the exam; future order pending → cancelled; reschedule releases;
  early exam releases; DOB mismatch, unknown patient, unmapped authority, unmatched
  procedure, duplicate, malformed, non-HL7 and ADT messages each handled with the right ACK.
