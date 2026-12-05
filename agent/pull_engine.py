"""
pull_engine.py — HTTP polling consumer for remote routing commands.

Polls the server for pending study routing commands, downloads DICOM instances
via HTTPS, and C-STOREs them to a local destination AE.

Follows the same start/stop/worker pattern as uploader.py.
"""

import os
import shutil
import asyncio
import hashlib
import logging
import tempfile
from pathlib import Path

import aiohttp
from pynetdicom import AE
from pynetdicom.sop_class import Verification
from pydicom import dcmread

logger = logging.getLogger("dicom-agent")

MAX_RETRIES = 3
RETRY_DELAY = 5  # seconds
# Large DBT objects over a slow WAN can take many minutes: bound inactivity, not total time.
HTTP_TIMEOUT = aiohttp.ClientTimeout(total=None, sock_connect=30, sock_read=300)


class IntegrityError(Exception):
    """Downloaded bytes do not match the SHA-256 the server published."""


class PullEngine:
    def __init__(
        self,
        server_url: str,
        api_key: str,
        ae_title: str = "ARCHIVE_SCU",
        workers: int = 2,
        poll_interval: int = 2,
        instance_concurrency: int = 4,
    ):
        self.server_url = server_url.rstrip("/")
        self.api_key = api_key
        self.ae_title = ae_title
        self.workers = workers
        self.poll_interval = poll_interval
        self.instance_concurrency = instance_concurrency
        self._tasks: list[asyncio.Task] = []
        self._session: aiohttp.ClientSession | None = None
        # Cloud relay downloads go straight to Azure with a SAS URL: no API key on those requests.
        self._relay_session: aiohttp.ClientSession | None = None

    async def start(self):
        self._session = aiohttp.ClientSession(
            headers={"X-Api-Key": self.api_key},
            timeout=HTTP_TIMEOUT,
        )
        self._relay_session = aiohttp.ClientSession(timeout=HTTP_TIMEOUT)
        for i in range(self.workers):
            task = asyncio.create_task(self._worker(i), name=f"pull-worker-{i}")
            self._tasks.append(task)
        logger.info("Pull engine started with %d workers (poll_interval=%ds, instance_concurrency=%d)",
                     self.workers, self.poll_interval, self.instance_concurrency)

    def update_concurrency(self, new_value: int):
        self.instance_concurrency = new_value
        logger.info("Pull engine instance concurrency updated to %d", new_value)

    async def stop(self):
        for task in self._tasks:
            task.cancel()
        if self._session:
            await self._session.close()
        if self._relay_session:
            await self._relay_session.close()

    async def _worker(self, worker_id: int):
        while True:
            try:
                commands = await self._poll_for_work()
                if not commands:
                    await asyncio.sleep(self.poll_interval)
                    continue

                for cmd in commands:
                    logger.info("[W%d] Received routing command: study=%s → %s@%s:%s",
                                worker_id, cmd.get("study_uid"),
                                cmd.get("destination_ae_title"),
                                cmd.get("destination_host"),
                                cmd.get("destination_port"))
                    try:
                        await self._process(cmd, worker_id)
                    except Exception as e:
                        logger.exception("[W%d] Error processing command: %s", worker_id, e)
            except asyncio.CancelledError:
                break
            except Exception as e:
                logger.exception("[W%d] Unexpected error in pull worker: %s", worker_id, e)
                await asyncio.sleep(RETRY_DELAY)

    async def _poll_for_work(self) -> list | None:
        assert self._session
        try:
            url = f"{self.server_url}/ingest/pending-routes?agent_ae={self.ae_title}"
            async with self._session.get(url) as resp:
                if resp.status != 200:
                    body = await resp.text()
                    logger.warning("Pending routes returned %d: %s", resp.status, body[:500])
                    return None
                data = await resp.json()
                return data if data else None
        except Exception as e:
            logger.warning("Pending routes request failed: %s", e)
            return None

    async def _process(self, command: dict, worker_id: int) -> bool:
        study_uid = command.get("study_uid", "")
        dest_ae = command.get("destination_ae_title", "")
        dest_host = command.get("destination_host", "")
        dest_port = int(command.get("destination_port", 104))
        dest_id = command.get("destination_id")
        routing_log_id = command.get("id")

        # 1. Get instance list for this study (relayed routes: staged copies with Azure URLs)
        instances = await self._get_instances(study_uid, routing_log_id)
        if instances is None:
            logger.error("[W%d] Could not retrieve instance list for study %s", worker_id, study_uid)
            return False

        logger.info("[W%d] Study %s has %d instances to deliver (concurrency=%d)",
                    worker_id, study_uid, len(instances), self.instance_concurrency)

        # 2. Download and C-STORE instances with bounded concurrency
        sem = asyncio.Semaphore(self.instance_concurrency)

        async def deliver_one(inst: dict) -> bool:
            async with sem:
                return await self._deliver_instance(
                    inst, dest_ae, dest_host, dest_port, worker_id,
                    destination_id=dest_id,
                )

        results = await asyncio.gather(
            *(deliver_one(inst) for inst in instances)
        )
        success_count = sum(1 for r in results if r)

        # 3. Acknowledge delivery to server — or report the failure (the server re-publishes
        #    the route after its claim expires)
        if success_count == len(instances) and routing_log_id:
            await self._ack_delivery(routing_log_id)
        elif routing_log_id:
            await self._report_failure(
                routing_log_id, success_count,
                f"delivered {success_count}/{len(instances)} instance(s) to {dest_ae}@{dest_host}:{dest_port}")

        logger.info("[W%d] Study %s: delivered %d/%d instances",
                    worker_id, study_uid, success_count, len(instances))
        return success_count == len(instances)

    async def _deliver_instance(self, inst: dict, dest_ae: str,
                                dest_host: str, dest_port: int,
                                worker_id: int, destination_id: int | None = None) -> bool:
        instance_uid = inst.get("instance_uid", "")
        for attempt in range(1, MAX_RETRIES + 1):
            try:
                tmp_path = await self._download_instance(inst, destination_id=destination_id)
                if tmp_path is None:
                    logger.error("[W%d] Download failed for %s (attempt %d/%d)",
                                 worker_id, instance_uid, attempt, MAX_RETRIES)
                    await asyncio.sleep(RETRY_DELAY * attempt)
                    continue

                loop = asyncio.get_event_loop()
                ok = await loop.run_in_executor(
                    None, self._cstore, tmp_path, dest_ae, dest_host, dest_port
                )

                # Clean up temp file and its private directory
                shutil.rmtree(os.path.dirname(tmp_path), ignore_errors=True)

                if ok:
                    logger.info("[W%d] C-STORE success: %s → %s@%s:%d",
                                worker_id, instance_uid, dest_ae, dest_host, dest_port)
                    return True
                else:
                    logger.error("[W%d] C-STORE failed for %s (attempt %d/%d)",
                                 worker_id, instance_uid, attempt, MAX_RETRIES)
                    await asyncio.sleep(RETRY_DELAY * attempt)

            except Exception as e:
                logger.exception("[W%d] Error delivering %s (attempt %d/%d): %s",
                                 worker_id, instance_uid, attempt, MAX_RETRIES, e)
                await asyncio.sleep(RETRY_DELAY * attempt)
        return False

    async def _get_instances(self, study_uid: str, route_id: int | None = None) -> list | None:
        assert self._session
        try:
            url = f"{self.server_url}/ingest/studies/{study_uid}/instances"
            if route_id is not None:
                url += f"?route_id={route_id}"
            async with self._session.get(url) as resp:
                if resp.status != 200:
                    body = await resp.text()
                    logger.warning("Instance list returned %d: %s", resp.status, body[:500])
                    return None
                return await resp.json()
        except Exception as e:
            logger.warning("Instance list request failed: %s", e)
            return None

    async def _download_instance(self, inst: dict, destination_id: int | None = None) -> str | None:
        """
        Downloads one instance to a private temp dir. Cloud relay entries carry a direct
        Azure SAS ``download_url`` and the ``download_sha256`` of the staged bytes; the file
        is rejected (and retried) if the hash does not match.
        """
        assert self._session and self._relay_session
        instance_uid = inst.get("instance_uid", "")
        relay_url = inst.get("download_url")
        expected = inst.get("download_sha256")
        tmp_dir = None
        try:
            if relay_url:
                session, url = self._relay_session, relay_url
            else:
                session = self._session
                url = f"{self.server_url}/ingest/instances/{instance_uid}/download"
                if destination_id is not None:
                    url += f"?destination_id={destination_id}"
            async with session.get(url) as resp:
                if resp.status != 200:
                    body = await resp.text()
                    logger.warning("Download %s%s returned %d: %s", instance_uid,
                                   " (relay)" if relay_url else "", resp.status, body[:500])
                    return None
                tmp_dir = tempfile.mkdtemp(prefix="pull_")
                tmp_path = os.path.join(tmp_dir, f"{instance_uid}.dcm")
                digest = hashlib.sha256()
                with open(tmp_path, "wb") as f:
                    async for chunk in resp.content.iter_chunked(1 << 20):
                        digest.update(chunk)
                        f.write(chunk)
            if expected and digest.hexdigest().lower() != expected.lower():
                raise IntegrityError(f"SHA-256 mismatch for {instance_uid}: "
                                     f"got {digest.hexdigest()}, expected {expected}")
            return tmp_path
        except Exception as e:
            logger.warning("Download failed for %s: %s", instance_uid, e)
            if tmp_dir:
                shutil.rmtree(tmp_dir, ignore_errors=True)
            return None

    def _cstore(self, dcm_path: str, ae_title: str, host: str, port: int) -> bool:
        """
        Synchronous C-STORE SCU — called via run_in_executor.

        Only the header is parsed (to negotiate the presentation context); the
        dataset itself is sent straight from the file by pynetdicom, so a
        multi-gigabyte DBT object is never decoded or held in memory. The server
        always serves Part 10 files (it adds the preamble to legacy blobs).
        """
        try:
            hdr = dcmread(dcm_path, stop_before_pixels=True)
            ae = AE(ae_title=self.ae_title)
            ae.add_requested_context(hdr.SOPClassUID, hdr.file_meta.TransferSyntaxUID)

            assoc = ae.associate(host, port, ae_title=ae_title)
            if not assoc.is_established:
                logger.error("Could not associate with %s@%s:%d", ae_title, host, port)
                return False

            try:
                status = assoc.send_c_store(dcm_path)
            finally:
                assoc.release()

            if status and status.Status == 0x0000:
                return True
            else:
                logger.error("C-STORE returned status: %s", status)
                return False
        except Exception as e:
            logger.exception("C-STORE exception: %s", e)
            return False

    async def _report_failure(self, routing_log_id: int, delivered: int, error: str):
        assert self._session
        try:
            url = f"{self.server_url}/ingest/remote-routing/{routing_log_id}/fail"
            async with self._session.post(url, json={"error": error, "delivered": delivered}) as resp:
                if resp.status != 200:
                    logger.warning("Failure report returned %d", resp.status)
        except Exception as e:
            logger.warning("Failure report request failed: %s", e)

    async def _ack_delivery(self, routing_log_id: int):
        assert self._session
        try:
            url = f"{self.server_url}/ingest/remote-routing/{routing_log_id}/ack"
            async with self._session.post(url) as resp:
                if resp.status == 200:
                    logger.info("Acknowledged delivery for routing log %d", routing_log_id)
                else:
                    body = await resp.text()
                    logger.warning("Ack returned %d: %s", resp.status, body[:500])
        except Exception as e:
            logger.warning("Ack request failed: %s", e)
