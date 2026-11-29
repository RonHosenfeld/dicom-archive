"""
uploader.py — Async upload engine for the 3-step ingest handshake.

Steps per file:
  1. POST /ingest/prepare  → get upload URL + instance_id
  2. PUT  .dcm to blob     → server verifies SHA-256 of the bytes it stores
  3. POST /ingest/confirm  → mark stored, trigger routing
  4. Delete local staging file + metadata sidecar

Durability model
----------------
The staging directory IS the queue. Every accepted instance is staged as a
pair of files that were fsync'd before the modality was told "success":

    <staging>/<instance_uid>.dcm    exact bytes received over C-STORE
    <staging>/<instance_uid>.json   metadata for the prepare call

The in-memory asyncio queue is only a work list. On startup the engine
rescans staging and re-enqueues every pair it finds, and a periodic sweeper
re-enqueues anything that failed earlier (exponential backoff, no retry cap).
A staged instance therefore leaves staging only by being confirmed stored on
the server — never by exhausting retries or by an agent restart.
"""

import os
import json
import time
import asyncio
import logging
import hashlib
from pathlib import Path

import aiohttp

logger = logging.getLogger("dicom-agent.uploader")

QUICK_RETRIES = 3          # immediate attempts per pass before deferring to the sweeper
QUICK_RETRY_DELAY = 2      # seconds (multiplied by attempt number)
BACKOFF_BASE = 15          # seconds; deferred retries back off 15s, 30s, 60s … up to BACKOFF_MAX
BACKOFF_MAX = 600          # seconds
SWEEP_INTERVAL = 30        # seconds between staging sweeps
UPLOAD_SOCK_READ_TIMEOUT = 300  # seconds of *inactivity* tolerated; no cap on total upload time


def sha256_of_file(path: str) -> str:
    h = hashlib.sha256()
    with open(path, "rb") as f:
        for chunk in iter(lambda: f.read(1 << 20), b""):
            h.update(chunk)
    return h.hexdigest()


def _fsync_write(path: Path, data: bytes) -> None:
    """Write bytes to <path>.tmp, fsync, then atomically rename into place."""
    tmp = path.with_name(path.name + ".tmp")
    with open(tmp, "wb") as f:
        f.write(data)
        f.flush()
        os.fsync(f.fileno())
    os.replace(tmp, path)


def _fsync_dir(path: Path) -> None:
    """Persist directory entries (renames) — no-op on platforms that can't open dirs."""
    try:
        fd = os.open(path, os.O_RDONLY)
    except OSError:
        return
    try:
        os.fsync(fd)
    except OSError:
        pass
    finally:
        os.close(fd)


def stage_instance(staging_dir: Path, instance_uid: str, raw: bytes, metadata: dict) -> Path:
    """
    Durably stage one received instance. Returns the .dcm path.
    The .json sidecar is written last: a .dcm without a sidecar is an incomplete
    write and is ignored (and cleaned up) by the sweeper.
    """
    dcm_path = staging_dir / f"{instance_uid}.dcm"
    meta_path = staging_dir / f"{instance_uid}.json"
    _fsync_write(dcm_path, raw)
    _fsync_write(meta_path, json.dumps(metadata).encode())
    _fsync_dir(staging_dir)
    return dcm_path


class UploadEngine:
    def __init__(self, server_url: str, api_key: str, staging_dir: Path, workers: int = 4):
        self.server_url = server_url.rstrip("/")
        self.api_key = api_key
        self.staging_dir = Path(staging_dir)
        self.workers = workers
        self.queue: asyncio.Queue = asyncio.Queue()
        self._session: aiohttp.ClientSession | None = None
        self._upload_session: aiohttp.ClientSession | None = None
        self._tasks: list[asyncio.Task] = []
        # instance_uid → bookkeeping; guarded by running on a single event loop
        self._inflight: set[str] = set()
        self._failures: dict[str, int] = {}
        self._next_attempt: dict[str, float] = {}

    # ── lifecycle ────────────────────────────────────────────────────────────

    async def start(self):
        self._session = aiohttp.ClientSession(
            headers={
                "X-Api-Key": self.api_key,
                "Content-Type": "application/json",
            },
            timeout=aiohttp.ClientTimeout(total=60),
        )
        # Large objects (DBT can be several GB): bound inactivity, not total duration.
        self._upload_session = aiohttp.ClientSession(
            timeout=aiohttp.ClientTimeout(total=None, sock_connect=30,
                                          sock_read=UPLOAD_SOCK_READ_TIMEOUT),
        )
        for i in range(self.workers):
            self._tasks.append(asyncio.create_task(self._worker(i), name=f"upload-worker-{i}"))
        self._tasks.append(asyncio.create_task(self._sweeper(), name="staging-sweeper"))

        recovered = self.sweep()
        if recovered:
            logger.warning("Recovered %d staged instance(s) from a previous run", recovered)
        logger.info("Upload engine started with %d workers (staging=%s)", self.workers, self.staging_dir)

    async def stop(self):
        for task in self._tasks:
            task.cancel()
        for s in (self._session, self._upload_session):
            if s:
                await s.close()

    # ── queueing ─────────────────────────────────────────────────────────────

    def enqueue_nowait(self, instance_uid: str) -> bool:
        """Queue a staged instance unless it is already queued or being processed."""
        if instance_uid in self._inflight:
            return False
        self._inflight.add(instance_uid)
        self.queue.put_nowait(instance_uid)
        return True

    async def enqueue(self, instance_uid: str):
        """Called (via run_coroutine_threadsafe) by the C-STORE handler after staging."""
        self._failures.pop(instance_uid, None)
        self._next_attempt.pop(instance_uid, None)
        self.enqueue_nowait(instance_uid)

    def sweep(self) -> int:
        """Enqueue every complete staged pair that is due. Returns how many were queued."""
        now = time.monotonic()
        queued = 0
        for meta_path in self.staging_dir.glob("*.json"):
            uid = meta_path.stem
            if uid in self._inflight or self._next_attempt.get(uid, 0) > now:
                continue
            if not (self.staging_dir / f"{uid}.dcm").exists():
                logger.error("Staged metadata %s has no .dcm — removing orphan sidecar", meta_path.name)
                meta_path.unlink(missing_ok=True)
                continue
            if self.enqueue_nowait(uid):
                queued += 1
        return queued

    def backlog(self) -> tuple[int, int]:
        """(number of staged instances not yet confirmed, age in seconds of the oldest)."""
        count, oldest = 0, None
        for meta_path in self.staging_dir.glob("*.json"):
            count += 1
            try:
                m = meta_path.stat().st_mtime
                oldest = m if oldest is None else min(oldest, m)
            except FileNotFoundError:
                pass
        age = int(time.time() - oldest) if oldest else 0
        return count, age

    async def _sweeper(self):
        while True:
            try:
                await asyncio.sleep(SWEEP_INTERVAL)
                n = self.sweep()
                if n:
                    logger.info("Sweeper re-queued %d staged instance(s)", n)
            except asyncio.CancelledError:
                break
            except Exception as e:
                logger.exception("Staging sweeper error: %s", e)

    # ── workers ──────────────────────────────────────────────────────────────

    async def _worker(self, worker_id: int):
        while True:
            try:
                uid = await self.queue.get()
            except asyncio.CancelledError:
                break
            try:
                ok = await self._process(uid, worker_id)
                if ok:
                    self._failures.pop(uid, None)
                    self._next_attempt.pop(uid, None)
                else:
                    n = self._failures.get(uid, 0) + 1
                    self._failures[uid] = n
                    delay = min(BACKOFF_MAX, BACKOFF_BASE * (2 ** (n - 1)))
                    self._next_attempt[uid] = time.monotonic() + delay
                    logger.error("[W%d] %s still not stored after %d pass(es) — will retry in %ds "
                                 "(file is safe in staging)", worker_id, uid, n, delay)
            except asyncio.CancelledError:
                break
            except Exception as e:
                logger.exception("Worker %d unexpected error: %s", worker_id, e)
            finally:
                self._inflight.discard(uid)
                self.queue.task_done()

    async def _process(self, instance_uid: str, worker_id: int) -> bool:
        local_path = str(self.staging_dir / f"{instance_uid}.dcm")
        meta_path = self.staging_dir / f"{instance_uid}.json"
        try:
            metadata = json.loads(meta_path.read_text())
        except FileNotFoundError:
            return True  # already completed by another path
        logger.info("[W%d] Processing %s", worker_id, instance_uid)

        for attempt in range(1, QUICK_RETRIES + 1):
            try:
                # ① Prepare — get upload URL (or learn the server already has these bytes)
                prep = await self._prepare(metadata)
                if not prep:
                    logger.warning("[W%d] Prepare failed for %s (attempt %d/%d)",
                                   worker_id, instance_uid, attempt, QUICK_RETRIES)
                    await asyncio.sleep(QUICK_RETRY_DELAY * attempt)
                    continue

                if prep.get("already_stored"):
                    logger.info("[W%d] ✓ %s already stored on server (identical SHA-256)",
                                worker_id, instance_uid)
                    self._remove_staged(local_path, meta_path, metadata["sha256"], worker_id)
                    return True

                # ② Upload .dcm — server hashes what it writes and rejects mismatches
                uploaded = await self._upload(local_path, prep["upload_url"])
                if not uploaded:
                    logger.warning("[W%d] Upload failed for %s (attempt %d/%d)",
                                   worker_id, instance_uid, attempt, QUICK_RETRIES)
                    await asyncio.sleep(QUICK_RETRY_DELAY * attempt)
                    continue

                # ③ Confirm
                confirmed = await self._confirm(prep["instance_id"], metadata["sha256"])
                if not confirmed:
                    logger.warning("[W%d] Confirm failed for %s (attempt %d/%d)",
                                   worker_id, instance_uid, attempt, QUICK_RETRIES)
                    await asyncio.sleep(QUICK_RETRY_DELAY * attempt)
                    continue

                # ④ Delete local staging pair — only now is the server copy authoritative
                self._remove_staged(local_path, meta_path, metadata["sha256"], worker_id)
                logger.info("[W%d] ✓ Uploaded and confirmed %s", worker_id, instance_uid)
                return True

            except Exception as e:
                logger.exception("[W%d] Error processing %s (attempt %d/%d): %s",
                                 worker_id, instance_uid, attempt, QUICK_RETRIES, e)
                await asyncio.sleep(QUICK_RETRY_DELAY * attempt)

        return False

    @staticmethod
    def _remove_staged(local_path: str, meta_path: Path, sha256: str, worker_id: int):
        # If the modality re-sent this instance with different bytes while we were
        # uploading, the staged pair now belongs to the newer copy — leave it for
        # the sweeper instead of deleting un-archived data.
        try:
            if json.loads(meta_path.read_text()).get("sha256") != sha256:
                logger.warning("[W%d] %s was re-staged with new content during upload — keeping it",
                               worker_id, meta_path.stem)
                return
        except (FileNotFoundError, ValueError):
            pass
        # Sidecar first: a .dcm without a sidecar is treated as garbage, never re-sent.
        for p in (meta_path, Path(local_path)):
            try:
                p.unlink(missing_ok=True)
            except OSError as e:
                logger.warning("[W%d] Could not delete staging file %s: %s", worker_id, p, e)

    # ── HTTP calls ───────────────────────────────────────────────────────────

    async def _prepare(self, metadata: dict) -> dict | None:
        assert self._session
        try:
            async with self._session.post(
                f"{self.server_url}/ingest/prepare",
                json=metadata,
            ) as resp:
                if resp.status != 200:
                    body = await resp.text()
                    logger.warning("Prepare returned %d: %s", resp.status, body[:500])
                    return None
                data = await resp.json()
                if not data.get("ok"):
                    logger.warning("Prepare rejected: %s", data)
                    return None
                return data
        except Exception as e:
            logger.warning("Prepare request failed: %s", e)
            return None

    async def _upload(self, local_path: str, upload_url: str) -> bool:
        """PUT the .dcm file to the upload URL (server-proxied or pre-signed)."""
        assert self._upload_session
        try:
            file_size = os.path.getsize(local_path)
            with open(local_path, "rb") as f:
                headers = {
                    "Content-Type": "application/dicom",
                    "Content-Length": str(file_size),
                    "X-Api-Key": self.api_key,
                }
                async with self._upload_session.put(upload_url, data=f, headers=headers) as resp:
                    if resp.status in (200, 201):
                        return True
                    body = await resp.text()
                    logger.warning("Upload returned %d: %s", resp.status, body[:500])
                    return False
        except Exception as e:
            logger.warning("Upload failed: %s", e)
            return False

    async def _confirm(self, instance_id: int, sha256: str) -> bool:
        assert self._session
        try:
            async with self._session.post(
                f"{self.server_url}/ingest/confirm",
                json={"instance_id": instance_id, "sha256": sha256},
            ) as resp:
                if resp.status != 200:
                    body = await resp.text()
                    logger.warning("Confirm returned %d: %s", resp.status, body[:500])
                    return False
                data = await resp.json()
                if data.get("routes_queued", 0) > 0:
                    logger.info("  Router: %d route(s) queued", data["routes_queued"])
                return data.get("ok", False)
        except Exception as e:
            logger.warning("Confirm request failed: %s", e)
            return False
