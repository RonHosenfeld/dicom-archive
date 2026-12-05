"""
agent.py — DICOM Archive Edge Agent

Accepts DICOM C-STORE associations from any modality (optimised for mammography).
For each received instance:
  1. Validates it is a real DICOM file with pixel data
  2. Checksums the exact bytes received (SHA-256) — lossless verification
  3. Durably stages them (fsync) BEFORE answering the modality with success
  4. Enqueues for 3-step upload handshake with the cloud server:
     ① POST /ingest/prepare   → get upload URL + instance_id
     ② PUT  .dcm to blob      → direct upload via pre-signed URL
     ③ POST /ingest/confirm   → mark stored, trigger routing
     ④ Delete local staging file

The agent has NO direct database access and NO cloud storage credentials.
All metadata writes go through the server API. File uploads use time-limited
pre-signed URLs / SAS tokens for maximum throughput with parallel workers.
"""

import os
import sys
import logging
import hashlib
import shutil
import asyncio
import threading
from pathlib import Path
from datetime import datetime

from dotenv import load_dotenv
# AGENT_ENV_FILE lets a Windows Service point at its config outside the install
# folder; otherwise .env is found next to / above the working directory.
load_dotenv(os.getenv("AGENT_ENV_FILE") or None)

import urllib.request
import urllib.error
import json as _json

import pydicom
from pynetdicom import AE, evt, AllStoragePresentationContexts, ALL_TRANSFER_SYNTAXES
from pynetdicom.sop_class import Verification

from uploader import UploadEngine, stage_instance
from pull_engine import PullEngine

# ── Logging ───────────────────────────────────────────────────────────────────

SEQ_URL = os.getenv("SEQ_URL", "").rstrip("/")

if SEQ_URL:
    from seqlog import log_to_seq
    log_to_seq(
        server_url=SEQ_URL,
        level=logging.INFO,
        batch_size=10,
        auto_flush_timeout=2,
        override_root_logger=True,
        additional_handlers=[logging.StreamHandler(sys.stdout)],
    )
    logger = logging.getLogger("dicom-agent")
    logger.info("Seq logging enabled at %s", SEQ_URL)
else:
    # LOG_PATH (set by the Windows Service install): daily rolling files kept 30 days.
    # Otherwise: stdout + ./agent.log, as before.
    _log_dir = os.getenv("LOG_PATH", "").strip()
    if _log_dir:
        from logging.handlers import TimedRotatingFileHandler
        Path(_log_dir).mkdir(parents=True, exist_ok=True)
        _handlers = [TimedRotatingFileHandler(
            Path(_log_dir) / f"agent-{os.getenv('AE_TITLE', 'ARCHIVE_SCP')}.log",
            when="midnight", backupCount=30, encoding="utf-8")]
    else:
        _handlers = [logging.StreamHandler(sys.stdout), logging.FileHandler("agent.log")]
    logging.basicConfig(
        level=logging.INFO,
        format="%(asctime)s [%(levelname)s] %(name)s — %(message)s",
        handlers=_handlers,
    )
    logger = logging.getLogger("dicom-agent")

AGENT_VERSION = "2.0.0"

# ── Config ────────────────────────────────────────────────────────────────────

AE_TITLE       = os.getenv("AE_TITLE",     "ARCHIVE_SCP")
LISTEN_PORT    = int(os.getenv("LISTEN_PORT", "11112"))
LISTEN_HOST    = os.getenv("LISTEN_HOST",  "0.0.0.0")
QUARANTINE     = Path(os.getenv("QUARANTINE_PATH", "./quarantine"))
STAGING_DIR    = Path(os.getenv("STAGING_PATH", "./staging"))
MAX_BYTES      = int(os.getenv("MAX_FILE_BYTES", "0"))  # 0 = unlimited
SERVER_URL     = os.getenv("SERVER_URL", os.getenv("ROUTER_URL", "")).rstrip("/")
AGENT_API_KEY  = os.getenv("AGENT_API_KEY", "")
UPLOAD_WORKERS = int(os.getenv("UPLOAD_WORKERS", "4"))
# Assigning authority used when a modality does not send (0010,0021) Issuer of Patient ID.
# Set one value per site/MRN domain so equal PatientIDs from different sites stay distinct.
DEFAULT_PATIENT_ID_ISSUER = os.getenv("DEFAULT_PATIENT_ID_ISSUER", "").strip()

REMOTE_ROUTING_ENABLED = os.getenv("REMOTE_ROUTING_ENABLED", "false").lower() in ("true", "1", "yes")
PULL_WORKERS = int(os.getenv("PULL_WORKERS", "2"))
INSTANCE_CONCURRENCY = int(os.getenv("INSTANCE_CONCURRENCY", "4"))

QUARANTINE.mkdir(parents=True, exist_ok=True)
STAGING_DIR.mkdir(parents=True, exist_ok=True)

# ── Upload engine (initialized in run()) ─────────────────────────────────────

upload_engine: UploadEngine | None = None
_event_loop: asyncio.AbstractEventLoop | None = None

# ── Registration + Heartbeat ──────────────────────────────────────────────────

def _get_host() -> str:
    import socket
    try:
        return socket.gethostname()
    except Exception:
        return "unknown"

def _server_post(path: str, payload: dict, label: str = ""):
    """POST JSON to the server with API key auth."""
    if not SERVER_URL:
        return None
    data = _json.dumps(payload).encode()
    try:
        req = urllib.request.Request(
            f"{SERVER_URL}{path}",
            data=data,
            headers={
                "Content-Type": "application/json",
                "X-Api-Key": AGENT_API_KEY,
            },
            method="POST",
        )
        with urllib.request.urlopen(req, timeout=5) as resp:
            return _json.loads(resp.read())
    except Exception as e:
        logger.warning(f"  Server {label or path} failed: {e}")
        return None

def register_with_server():
    result = _server_post("/ingest/register", {
        "ae_title":                AE_TITLE,
        "host":                    _get_host(),
        "listen_port":             LISTEN_PORT,
        "storage_backend":         "edge",
        "version":                 AGENT_VERSION,
        "remote_routing_enabled":  REMOTE_ROUTING_ENABLED,
    }, label="registration")
    if result and result.get("ok"):
        logger.info(f"Registered with server as [{AE_TITLE}]")
        _apply_config(result.get("config"))
    else:
        logger.warning("Could not register with server — will retry on next heartbeat")

def _heartbeat_loop(interval: int = 60):
    import threading
    _counter = {"since_last": 0}

    def beat():
        while True:
            import time
            time.sleep(interval)
            delta = _counter["since_last"]
            _counter["since_last"] = 0
            backlog, oldest_age = upload_engine.backlog() if upload_engine else (0, 0)
            if backlog:
                logger.warning("Staging backlog: %d instance(s) not yet stored on server "
                               "(oldest %ds)", backlog, oldest_age)
            payload = {
                "ae_title":               AE_TITLE,
                "instances_delta":        delta,
                "staging_backlog":        backlog,
                "staging_oldest_seconds": oldest_age,
            }
            try:
                # Staging is the agent's safety queue: the server alerts when its disk runs low.
                import shutil
                usage = shutil.disk_usage(STAGING_DIR)
                payload["staging_free_bytes"] = usage.free
                payload["staging_total_bytes"] = usage.total
            except OSError:
                pass
            result = _server_post("/ingest/heartbeat", payload, label="heartbeat")
            if result is None:
                register_with_server()
            elif result.get("ok"):
                _apply_config(result.get("config"))

    t = threading.Thread(target=beat, daemon=True, name="heartbeat")
    t.start()
    return _counter

_instance_counter = {"since_last": 0}
_pull_engine: PullEngine | None = None


def _apply_config(config: dict | None):
    """Apply server-pushed configuration to this agent."""
    global INSTANCE_CONCURRENCY
    if not config:
        return
    ic = config.get("instance_concurrency")
    if ic is not None and ic != INSTANCE_CONCURRENCY:
        old = INSTANCE_CONCURRENCY
        INSTANCE_CONCURRENCY = ic
        logger.info("Config update: instance_concurrency %d → %d", old, ic)
        if _pull_engine is not None:
            _pull_engine.update_concurrency(ic)


# SOP Class UID roots for storage objects that never contain pixel data.
NON_IMAGE_SOP_CLASS_PREFIXES = (
    "1.2.840.10008.5.1.4.1.1.88.",    # Structured Reports (incl. Mammography CAD, KO, dose)
    "1.2.840.10008.5.1.4.1.1.11.",    # Presentation States
    "1.2.840.10008.5.1.4.1.1.104.",   # Encapsulated PDF / CDA / STL
    "1.2.840.10008.5.1.4.1.1.66",     # Raw Data, Spatial Registration, Fiducials
    "1.2.840.10008.5.1.4.1.1.9.",     # Waveforms
)


# ── DICOM validation ──────────────────────────────────────────────────────────

def validate(ds, size: int) -> tuple[bool, str]:
    for tag in ("SOPInstanceUID", "StudyInstanceUID", "SeriesInstanceUID"):
        if not hasattr(ds, tag):
            return False, f"Missing {tag}"

    # Image objects must carry pixel data; non-image objects that belong in a study
    # (CAD / dose SRs, key-object selections, presentation states, encapsulated
    # documents, raw data) legitimately do not.
    has_pixels = any(hasattr(ds, kw) for kw in ("PixelData", "FloatPixelData", "DoubleFloatPixelData"))
    if not has_pixels and not str(getattr(ds, "SOPClassUID", "")).startswith(NON_IMAGE_SOP_CLASS_PREFIXES):
        return False, "No PixelData"

    if MAX_BYTES > 0:
        if size > MAX_BYTES:
            return False, f"File {size} bytes exceeds limit {MAX_BYTES}"

    modality = str(getattr(ds, "Modality", ""))
    if modality == "MG":
        if not (getattr(ds, "Laterality", None) or getattr(ds, "ImageLaterality", None)):
            logger.warning("Mammo image missing Laterality / ImageLaterality tag")
        if not getattr(ds, "ViewPosition", None):
            logger.warning("Mammo image missing ViewPosition tag")

    return True, "ok"


# ── Core handler ──────────────────────────────────────────────────────────────

def handle_store(event):
    """
    Called for every C-STORE request received.

    The modality is only told "success" once the instance is durably staged
    (fsync'd .dcm + metadata sidecar). From that point the staging directory
    is the source of truth until the server confirms the instance is stored.
    """
    sending_ae = event.assoc.requestor.ae_title.strip()
    instance_uid = "UNKNOWN"
    raw = None

    try:
        # Exact bytes as received: 128-byte preamble + "DICM" + File Meta + the
        # dataset exactly as the modality encoded it. Nothing is re-encoded, so
        # private tags and vendor quirks are archived bit-for-bit.
        raw = event.encoded_dataset(include_meta=True)

        # Decoded view — used only for validation and indexing metadata.
        ds = event.dataset
        ds.file_meta = event.file_meta
        instance_uid = str(ds.SOPInstanceUID)
        logger.info(f"Receiving  {instance_uid}  from  [{sending_ae}]")

        # ── Validate ──
        ok, reason = validate(ds, len(raw))
        if not ok:
            logger.error(f"Validation FAILED for {instance_uid}: {reason}")
            _quarantine_bytes(raw, instance_uid, reason)
            return 0xA700

        # ── Checksum ──
        checksum   = hashlib.sha256(raw).hexdigest()
        size_bytes = len(raw)
        logger.info(f"  SHA-256: {checksum}  size: {size_bytes:,} bytes")

        # ── Build metadata for upload handshake ──
        study_date = str(getattr(ds, "StudyDate", "UNKNOWN"))
        metadata = {
            "ae_title":        AE_TITLE,
            "sending_ae":      sending_ae,
            # None (not "UNKNOWN") when absent — the server gives each such study its
            # own placeholder patient instead of merging them.
            "patient_id":      str(getattr(ds, "PatientID", "") or "").strip() or None,
            "issuer_of_patient_id": (str(getattr(ds, "IssuerOfPatientID", "") or "").strip()
                                     or DEFAULT_PATIENT_ID_ISSUER or None),
            "patient_name":    str(getattr(ds, "PatientName", "")) or None,
            "patient_birth_date": str(getattr(ds, "PatientBirthDate", "") or "") or None,
            "patient_sex":     str(getattr(ds, "PatientSex", "") or "") or None,
            "study_uid":       str(ds.StudyInstanceUID),
            "study_date":      study_date,
            "series_uid":      str(ds.SeriesInstanceUID),
            "instance_uid":    instance_uid,
            "modality":        str(getattr(ds, "Modality", "") or ""),
            "body_part":       str(getattr(ds, "BodyPartExamined", "") or ""),
            "file_size_bytes": size_bytes,
            "sha256":          checksum,
            # Exam-level
            "study_description":    str(getattr(ds, "StudyDescription", "") or "") or None,
            "accession_number":     str(getattr(ds, "AccessionNumber", "") or "") or None,
            "referring_physician":  str(getattr(ds, "ReferringPhysicianName", "") or "") or None,
            # Series-level
            "series_number":        int(getattr(ds, "SeriesNumber", 0) or 0) or None,
            "series_description":   str(getattr(ds, "SeriesDescription", "") or "") or None,
            # MG equipment usually sends only ImageLaterality (0020,0062), not series Laterality.
            "laterality":           str(getattr(ds, "Laterality", "") or getattr(ds, "ImageLaterality", "") or "") or None,
            "view_position":        str(getattr(ds, "ViewPosition", "") or "") or None,
            # Instance-level
            "instance_number":      int(getattr(ds, "InstanceNumber", 0) or 0) or None,
            "transfer_syntax":      str(getattr(ds.file_meta, "TransferSyntaxUID", "") or "") or None,
            "rows":                 int(getattr(ds, "Rows", 0) or 0) or None,
            "columns":              int(getattr(ds, "Columns", 0) or 0) or None,
            "sop_class_uid":        str(getattr(ds, "SOPClassUID", "") or "") or None,
        }

        # ── Durably stage (fsync) — only after this may we report success ──
        stage_instance(STAGING_DIR, instance_uid, raw, metadata)

        # ── Hand to the upload engine (the sweeper is the safety net if this is missed) ──
        if upload_engine and _event_loop:
            asyncio.run_coroutine_threadsafe(upload_engine.enqueue(instance_uid), _event_loop)
        else:
            logger.warning("Upload engine not running — %s staged for later upload", instance_uid)

        _instance_counter["since_last"] += 1
        logger.info(f"  ✓ Staged  {instance_uid}")
        return 0x0000  # C-STORE success

    except Exception as e:
        logger.exception(f"Unexpected error processing {instance_uid}: {e}")
        if raw is not None:
            _quarantine_bytes(raw, instance_uid, str(e))
        return 0xA700


def _quarantine_bytes(raw: bytes, uid: str, reason: str):
    dest = QUARANTINE / f"{uid}_{datetime.utcnow().strftime('%Y%m%d_%H%M%S')}.dcm"
    try:
        dest.write_bytes(raw)
        dest.with_suffix(".reason.txt").write_text(reason)
        logger.warning(f"  → Quarantined {dest}  reason: {reason}")
    except Exception as e:
        logger.error(f"  Could not quarantine {uid}: {e}")


# ── C-ECHO handler ────────────────────────────────────────────────────────────

def handle_echo(event):
    logger.info(f"C-ECHO from [{event.assoc.requestor.ae_title.strip()}]")
    return 0x0000


# ── Async event loop (runs in background thread) ─────────────────────────────

def _start_async_loop(loop: asyncio.AbstractEventLoop, engine: UploadEngine):
    asyncio.set_event_loop(loop)
    loop.run_until_complete(engine.start())
    loop.run_forever()


# ── Build and start the AE ────────────────────────────────────────────────────

def run():
    global upload_engine, _event_loop, _instance_counter, _pull_engine

    # ── Start upload engine in a background asyncio loop ──
    if SERVER_URL and AGENT_API_KEY:
        _event_loop = asyncio.new_event_loop()
        upload_engine = UploadEngine(
            server_url=SERVER_URL,
            api_key=AGENT_API_KEY,
            staging_dir=STAGING_DIR,
            workers=UPLOAD_WORKERS,
        )
        loop_thread = threading.Thread(
            target=_start_async_loop,
            args=(_event_loop, upload_engine),
            daemon=True,
            name="upload-loop",
        )
        loop_thread.start()
        logger.info("Upload engine thread started (%d workers)", UPLOAD_WORKERS)
    else:
        if not SERVER_URL:
            logger.warning("SERVER_URL not set — uploads disabled")
        if not AGENT_API_KEY:
            logger.warning("AGENT_API_KEY not set — uploads disabled")

    ae = AE(ae_title=AE_TITLE)

    # Accept C-ECHO (Verification)
    ae.add_supported_context(Verification)

    # Accept ALL storage SOP classes with ALL transfer syntaxes
    for cx in AllStoragePresentationContexts:
        ae.add_supported_context(cx.abstract_syntax, ALL_TRANSFER_SYNTAXES)

    handlers = [
        (evt.EVT_C_STORE, handle_store),
        (evt.EVT_C_ECHO,  handle_echo),
    ]

    logger.info(f"╔══════════════════════════════════════════╗")
    logger.info(f"║  DICOM Archive Edge Agent v{AGENT_VERSION}        ║")
    logger.info(f"║  AE Title : {AE_TITLE:<30}║")
    logger.info(f"║  Listening: {LISTEN_HOST}:{LISTEN_PORT:<26}║")
    logger.info(f"║  Server   : {SERVER_URL or 'not configured':<30}║")
    logger.info(f"║  Workers  : {UPLOAD_WORKERS:<30}║")
    logger.info(f"║  Staging  : {str(STAGING_DIR):<30}║")
    logger.info(f"╚══════════════════════════════════════════╝")

    # Register with server and start heartbeat thread
    if SERVER_URL and AGENT_API_KEY:
        register_with_server()
        _instance_counter = _heartbeat_loop(interval=60)

    # ── Start pull engine for remote routing ──
    if REMOTE_ROUTING_ENABLED:
        if _event_loop is None:
            _event_loop = asyncio.new_event_loop()
            loop_thread = threading.Thread(
                target=lambda: (asyncio.set_event_loop(_event_loop), _event_loop.run_forever()),
                daemon=True,
                name="pull-loop",
            )
            loop_thread.start()
        _pull_engine = PullEngine(
            server_url=SERVER_URL,
            api_key=AGENT_API_KEY,
            ae_title=AE_TITLE,
            workers=PULL_WORKERS,
            instance_concurrency=INSTANCE_CONCURRENCY,
        )
        asyncio.run_coroutine_threadsafe(_pull_engine.start(), _event_loop)
        logger.info("Pull engine started (%d workers, polling server)", PULL_WORKERS)

    ae.start_server(
        (LISTEN_HOST, LISTEN_PORT),
        evt_handlers=handlers,
        block=True,
    )


if __name__ == "__main__":
    try:
        run()
    except KeyboardInterrupt:
        # Ctrl+C, or the Windows Service wrapper stopping us. Staged files are
        # already fsync'd and are picked up again on the next start.
        logger.info("Shutting down")
