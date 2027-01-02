"""Redis state/heartbeat/cancel plane and hot-reload configuration manager."""

from __future__ import annotations

import json
import logging
import socket
import threading
from typing import Any, Callable, Protocol

import psutil
import redis

from .capabilities import (
    apply_cpu_affinity,
    detect_capabilities,
    is_within_schedule_window,
    probe_cpu_temp_c,
    probe_gpu_telemetry,
    self_clamp_config,
)
from .config import WorkerSettings
from .errors import WarningCodes
from .models import (
    WorkerCapabilities,
    WorkerConfig,
    WorkerHeartbeat,
    WorkerRuntimeMetrics,
    WorkerStatus,
    utc_now_iso,
)
from .pipeline.ocr_engine import apply_runtime_tuning

logger = logging.getLogger(__name__)


class AlertPublisher(Protocol):
    def publish_control(self, routing_key: str, payload: dict[str, Any]) -> None: ...


class ControlPlane:
    """Manages Redis heartbeat (10s, TTL 30s), CANCEL_JOB checks, and hot-reload config."""

    def __init__(
        self,
        settings: WorkerSettings,
        redis_client: Any | None = None,
        alert_publisher: AlertPublisher | None = None,
        verapdf_available: bool = False,
        onnx_models_loaded: list[str] | None = None,
    ) -> None:
        self.settings = settings
        self.redis = redis_client or redis.Redis(
            host=settings.redis_host,
            port=settings.redis_port,
            password=settings.redis_password or None,
            db=settings.redis_db,
            decode_responses=True,
        )
        self.alert_publisher = alert_publisher
        self.verapdf_available = verapdf_available
        self.onnx_models_loaded = onnx_models_loaded or []

        self._lock = threading.RLock()
        self._stop_event = threading.Event()
        self._heartbeat_thread: threading.Thread | None = None
        self._active_jobs = 0
        self._recent_ppm = 0.0
        self._hostname = socket.gethostname()

        self._capabilities: WorkerCapabilities = detect_capabilities(settings.nvme_tmp_dir)
        initial = WorkerConfig(
            max_processes=settings.ocr_processes,
            cpu_cores_affinity=settings.cpu_cores_affinity,
            queue_prefetch=settings.queue_prefetch,
            schedule_window=settings.schedule_window,
            accept_new_jobs=settings.accept_new_jobs,
            config_version=1,
            updated_by="startup-env",
            updated_at=utc_now_iso(),
        )
        self._active_config, reasons = self_clamp_config(initial, self._capabilities)
        apply_cpu_affinity(self._active_config.cpu_cores_affinity)
        apply_runtime_tuning(
            gpu_max_concurrent=self._active_config.gpu_max_concurrent,
            hybrid_cpu_slots=self._active_config.hybrid_cpu_slots,
            gpu_max_temp_c=self._active_config.gpu_max_temp_c,
            cpu_ocr_max_percent=self._active_config.cpu_ocr_max_percent,
            rec_batch_size=self._active_config.rec_batch_size,
        )
        if reasons:
            self._emit_clamp_warning(reasons, self._active_config)

    @property
    def active_config(self) -> WorkerConfig:
        with self._lock:
            return self._active_config

    @property
    def capabilities(self) -> WorkerCapabilities:
        with self._lock:
            return self._capabilities

    def set_active_jobs(self, count: int) -> None:
        with self._lock:
            self._active_jobs = max(0, count)

    def update_throughput(self, pages_per_min: float) -> None:
        with self._lock:
            self._recent_ppm = round(max(0.0, pages_per_min), 2)

    def can_accept_new_jobs(self) -> bool:
        cfg = self.active_config
        if not cfg.accept_new_jobs:
            return False
        return is_within_schedule_window(cfg.schedule_window, tz_name=self.settings.timezone)

    def current_status(self) -> WorkerStatus:
        cfg = self.active_config
        if not cfg.accept_new_jobs:
            return "DRAIN"
        if not is_within_schedule_window(cfg.schedule_window, tz_name=self.settings.timezone):
            return "PAUSED_SCHEDULE"
        return "ONLINE"

    def is_job_cancelled(self, job_id: str) -> tuple[bool, str | None]:
        """Check Redis key mod02:job:{job_id}:cancel before processing each page."""
        key = self.settings.redis_cancel_key(job_id)
        try:
            val = self.redis.get(key)
        except Exception as exc:
            logger.warning("Redis check for %s failed: %s", key, exc)
            return False, None
        if not val:
            return False, None
        if isinstance(val, bytes):
            val = val.decode("utf-8", errors="replace")
        try:
            parsed = json.loads(val)
            if isinstance(parsed, dict):
                return True, str(parsed.get("reason", "CANCEL_JOB"))
        except json.JSONDecodeError:
            pass
        return True, str(val)

    def load_persisted_config_if_present(self) -> None:
        """Load persisted config from Redis on startup and self-clamp if hardware shrunk."""
        key = self.settings.redis_config_key()
        try:
            raw = self.redis.get(key)
        except Exception as exc:
            logger.warning("Could not read persisted config %s: %s", key, exc)
            return
        if not raw:
            self._persist_active_config()
            return
        try:
            data = json.loads(raw)
            self.apply_hot_reload_config(data, emit_ack=False)
        except Exception as exc:
            logger.warning("Persisted config in Redis invalid (%s); keeping startup config", exc)

    def apply_hot_reload_config(
        self,
        payload: dict[str, Any],
        emit_ack: bool = True,
        on_applied: Callable[[WorkerConfig], None] | None = None,
    ) -> tuple[bool, WorkerConfig, list[str]]:
        """Validate, self-clamp, soft-apply hot-reload config without restarting container."""
        try:
            incoming = WorkerConfig.model_validate(payload)
        except Exception as exc:
            err_msg = f"Invalid worker config payload: {exc}"
            logger.error(err_msg)
            if emit_ack:
                self._emit_config_ack("ERROR", err_msg, payload)
            return False, self.active_config, [err_msg]

        with self._lock:
            self._capabilities = detect_capabilities(self.settings.nvme_tmp_dir)
            clamped, clamp_reasons = self_clamp_config(incoming, self._capabilities)
            apply_cpu_affinity(clamped.cpu_cores_affinity)
            apply_runtime_tuning(
                gpu_max_concurrent=clamped.gpu_max_concurrent,
                hybrid_cpu_slots=clamped.hybrid_cpu_slots,
                gpu_max_temp_c=clamped.gpu_max_temp_c,
                cpu_ocr_max_percent=clamped.cpu_ocr_max_percent,
                rec_batch_size=clamped.rec_batch_size,
            )
            self._active_config = clamped

        self._persist_active_config()
        if clamp_reasons:
            self._emit_clamp_warning(clamp_reasons, clamped)
        if on_applied is not None:
            on_applied(clamped)
        if emit_ack:
            self._emit_config_ack(
                "APPLIED",
                "Applied with self-clamp" if clamp_reasons else "Applied cleanly",
                clamped.model_dump(mode="json"),
                warnings=clamp_reasons,
            )
        return True, clamped, clamp_reasons

    def _persist_active_config(self) -> None:
        try:
            self.redis.set(
                self.settings.redis_config_key(),
                self.active_config.model_dump_json(),
            )
        except Exception as exc:
            logger.warning("Failed persisting active config to Redis: %s", exc)

    def _emit_config_ack(
        self,
        status: str,
        message: str,
        config_data: dict[str, Any],
        warnings: list[str] | None = None,
    ) -> None:
        if self.alert_publisher is None:
            return
        self.alert_publisher.publish_control(
            self.settings.rk_worker_ack(),
            {
                "node_id": self.settings.node_id,
                "status": status,
                "message": message,
                "warnings": warnings or [],
                "config": config_data,
                "timestamp": utc_now_iso(),
            },
        )

    def _emit_clamp_warning(self, reasons: list[str], clamped: WorkerConfig) -> None:
        logger.warning("Self-clamped worker config on %s: %s", self.settings.node_id, "; ".join(reasons))
        if self.alert_publisher is None:
            return
        self.alert_publisher.publish_control(
            self.settings.rk_worker_alert(),
            {
                "node_id": self.settings.node_id,
                "severity": "WARN",
                "code": WarningCodes.CONFIG_CLAMPED_WARN,
                "reasons": reasons,
                "effective_config": clamped.model_dump(mode="json"),
                "timestamp": utc_now_iso(),
            },
        )

    def build_heartbeat(self) -> WorkerHeartbeat:
        with self._lock:
            self._capabilities = detect_capabilities(self.settings.nvme_tmp_dir)
            caps = self._capabilities
            cfg = self._active_config
            active_jobs = self._active_jobs
            ppm = self._recent_ppm

        vm = psutil.virtual_memory()
        gpu_tel = probe_gpu_telemetry()
        metrics = WorkerRuntimeMetrics(
            active_jobs=active_jobs,
            pages_per_min=ppm,
            cpu_percent=round(psutil.cpu_percent(interval=None), 2),
            ram_used_gb=round(vm.used / (1024**3), 2),
            cpu_temp_c=probe_cpu_temp_c(),
            gpu_temp_c=gpu_tel["gpu_temp_c"],  # type: ignore[arg-type]
            gpu_util_percent=gpu_tel["gpu_util_percent"],  # type: ignore[arg-type]
            gpu_vram_used_mb=gpu_tel["gpu_vram_used_mb"],  # type: ignore[arg-type]
            verapdf_available=self.verapdf_available,
            onnx_models_loaded=list(self.onnx_models_loaded),
        )
        return WorkerHeartbeat(
            node_id=self.settings.node_id,
            hostname=self._hostname,
            status=self.current_status(),
            capabilities=caps,
            active_config=cfg,
            runtime_metrics=metrics,
        )

    def publish_heartbeat_once(self) -> WorkerHeartbeat:
        hb = self.build_heartbeat()
        try:
            self.redis.set(
                self.settings.redis_heartbeat_key(),
                hb.model_dump_json(),
                ex=self.settings.heartbeat_ttl_sec,
            )
        except Exception as exc:
            logger.warning("Failed writing heartbeat to Redis: %s", exc)
        return hb

    def start_heartbeat_loop(self) -> None:
        if self._heartbeat_thread is not None and self._heartbeat_thread.is_alive():
            return
        self._stop_event.clear()

        def _loop() -> None:
            while not self._stop_event.is_set():
                self.publish_heartbeat_once()
                self._stop_event.wait(self.settings.heartbeat_interval_sec)

        self._heartbeat_thread = threading.Thread(
            target=_loop,
            name=f"heartbeat-{self.settings.node_id}",
            daemon=True,
        )
        self._heartbeat_thread.start()

    def stop_heartbeat_loop(self) -> None:
        self._stop_event.set()
        if self._heartbeat_thread is not None:
            self._heartbeat_thread.join(timeout=3.0)

