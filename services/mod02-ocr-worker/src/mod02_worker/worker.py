"""RabbitMQ topology, priority queue consumer (high/normal/low), control channel & DLQ router."""

from __future__ import annotations

import json
import logging
import threading
import time
from typing import Any

import pika
from pydantic import ValidationError

from .config import WorkerSettings
from .control import ControlPlane
from .errors import ErrorCodes, Mod02Error
from .models import JobMetrics, OcrJobInbound, OcrJobResult, WorkerConfig
from .processor import BatchJobProcessor

logger = logging.getLogger(__name__)


class RabbitMqWorker:
    """Consumes priority queues, listens for hot-reload config, publishes results & DLQ errors."""

    def __init__(
        self,
        settings: WorkerSettings,
        control: ControlPlane,
        processor: BatchJobProcessor,
    ) -> None:
        self.settings = settings
        self.control = control
        self.processor = processor
        self._stop_event = threading.Event()
        self._pub_lock = threading.Lock()
        self._connection: pika.BlockingConnection | None = None
        self._channel: pika.adapters.blocking_connection.BlockingChannel | None = None

    def _connect(self) -> tuple[pika.BlockingConnection, pika.adapters.blocking_connection.BlockingChannel]:
        creds = pika.PlainCredentials(self.settings.rabbitmq_user, self.settings.rabbitmq_password)
        params = pika.ConnectionParameters(
            host=self.settings.rabbitmq_host,
            port=self.settings.rabbitmq_port,
            virtual_host=self.settings.rabbitmq_vhost,
            credentials=creds,
            heartbeat=60,
            blocked_connection_timeout=300,
        )
        conn = pika.BlockingConnection(params)
        ch = conn.channel()
        self.declare_topology(ch)
        return conn, ch

    def declare_topology(self, ch: pika.adapters.blocking_connection.BlockingChannel) -> None:
        """Idempotently declare SRS v3.3 / SAD v1.0 exchanges & queues (RabbitMQ 3.13 & 4.x)."""
        ch.exchange_declare(exchange=self.settings.exchange_jobs, exchange_type="direct", durable=True)
        ch.exchange_declare(exchange=self.settings.exchange_dlx, exchange_type="direct", durable=True)
        ch.exchange_declare(exchange=self.settings.exchange_control, exchange_type="topic", durable=True)
        ch.exchange_declare(exchange=self.settings.exchange_events, exchange_type="topic", durable=True)

        # Dead-letter queue (TTL 7 days)
        ch.queue_declare(
            queue=self.settings.queue_dlq,
            durable=True,
            arguments={"x-message-ttl": self.settings.rabbitmq_dlq_ttl_ms},
        )
        ch.queue_bind(
            queue=self.settings.queue_dlq,
            exchange=self.settings.exchange_dlx,
            routing_key="dlq.ocr",
        )

        # Priority job queues: high, normal, low
        priority_args = {
            "x-max-priority": 10,
            "x-dead-letter-exchange": self.settings.exchange_dlx,
            "x-dead-letter-routing-key": "dlq.ocr",
        }
        for q_name, rk in [
            (self.settings.queue_high, "high"),
            (self.settings.queue_normal, "normal"),
            (self.settings.queue_low, "low"),
        ]:
            ch.queue_declare(queue=q_name, durable=True, arguments=priority_args)
            ch.queue_bind(queue=q_name, exchange=self.settings.exchange_jobs, routing_key=rk)

        # Lightweight result & progress queue bound to ops.events.topic
        ch.queue_declare(queue=self.settings.queue_results, durable=True)
        for rk in ("ocr.job.completed", "ocr.job.cancelled", "ocr.job.failed", "ocr.job.progress"):
            ch.queue_bind(queue=self.settings.queue_results, exchange=self.settings.exchange_events, routing_key=rk)

        # Per-node control queue for hot-reload config updates
        ctrl_queue = f"mod02.control.{self.settings.node_id}"
        ch.queue_declare(queue=ctrl_queue, durable=True)
        ch.queue_bind(
            queue=ctrl_queue,
            exchange=self.settings.exchange_control,
            routing_key=self.settings.rk_worker_config(),
        )

    def publish_control(self, routing_key: str, payload: dict[str, Any]) -> None:
        with self._pub_lock:
            if self._channel is None or self._channel.is_closed:
                return
            self._channel.basic_publish(
                exchange=self.settings.exchange_control,
                routing_key=routing_key,
                body=json.dumps(payload, ensure_ascii=False).encode("utf-8"),
                properties=pika.BasicProperties(
                    content_type="application/json",
                    delivery_mode=2,
                ),
            )

    def publish_progress(self, payload: dict[str, Any]) -> None:
        with self._pub_lock:
            if self._channel is None or self._channel.is_closed:
                return
            try:
                self._channel.basic_publish(
                    exchange=self.settings.exchange_events,
                    routing_key="ocr.job.progress",
                    body=json.dumps(payload, ensure_ascii=False).encode("utf-8"),
                    properties=pika.BasicProperties(content_type="application/json", delivery_mode=1),
                )
            except Exception as exc:
                logger.debug("Non-fatal error publishing progress event: %s", exc)

    def publish_result(self, result: OcrJobResult) -> None:
        rk = f"ocr.job.{result.status.lower()}"
        with self._pub_lock:
            if self._channel is None or self._channel.is_closed:
                return
            self._channel.basic_publish(
                exchange=self.settings.exchange_events,
                routing_key=rk,
                body=result.model_dump_json().encode("utf-8"),
                properties=pika.BasicProperties(
                    content_type="application/json",
                    delivery_mode=2,
                ),
            )

    def publish_to_dlq(self, raw_body: bytes, error_code: str, error_message: str) -> None:
        with self._pub_lock:
            if self._channel is None or self._channel.is_closed:
                return
            self._channel.basic_publish(
                exchange=self.settings.exchange_dlx,
                routing_key="dlq.ocr",
                body=raw_body,
                properties=pika.BasicProperties(
                    content_type="application/json",
                    delivery_mode=2,
                    headers={
                        "x-error-code": error_code,
                        "x-error-message": error_message[:512],
                        "x-failed-node-id": self.settings.node_id,
                    },
                ),
            )

    def _drain_control_messages(self, ch: pika.adapters.blocking_connection.BlockingChannel) -> None:
        ctrl_queue = f"mod02.control.{self.settings.node_id}"
        while True:
            method, _props, body = ch.basic_get(queue=ctrl_queue, auto_ack=False)
            if method is None:
                break
            try:
                payload = json.loads(body.decode("utf-8"))
                self.control.apply_hot_reload_config(
                    payload,
                    emit_ack=True,
                    on_applied=lambda cfg: self._on_config_applied(ch, cfg),
                )
            except Exception as exc:
                logger.error("Failed parsing control message: %s", exc)
            finally:
                ch.basic_ack(delivery_tag=method.delivery_tag)

    @staticmethod
    def _on_config_applied(
        ch: pika.adapters.blocking_connection.BlockingChannel,
        cfg: WorkerConfig,
    ) -> None:
        try:
            ch.basic_qos(prefetch_count=cfg.queue_prefetch)
        except Exception as exc:
            logger.warning("Failed updating RabbitMQ QoS prefetch=%s: %s", cfg.queue_prefetch, exc)

    def _poll_next_priority_job(
        self,
        ch: pika.adapters.blocking_connection.BlockingChannel,
    ) -> tuple[Any, Any, bytes] | None:
        """Strictly prioritize high -> normal -> low queues."""
        for q_name in (self.settings.queue_high, self.settings.queue_normal, self.settings.queue_low):
            method, props, body = ch.basic_get(queue=q_name, auto_ack=False)
            if method is not None:
                return method, props, body
        return None

    def _handle_job_message(
        self,
        ch: pika.adapters.blocking_connection.BlockingChannel,
        method: Any,
        body: bytes,
    ) -> None:
        try:
            raw_data = json.loads(body.decode("utf-8"))
            job = OcrJobInbound.model_validate(raw_data)
        except (json.JSONDecodeError, ValidationError) as exc:
            err_msg = f"Invalid inbound job payload: {exc}"
            logger.error(err_msg)
            self.publish_to_dlq(body, ErrorCodes.ERR_MANIFEST_INVALID, err_msg)
            ch.basic_ack(delivery_tag=method.delivery_tag)
            return

        # Respect node_affinity if targeted to a different specific node
        if job.node_affinity and job.node_affinity != self.settings.node_id:
            ch.basic_nack(delivery_tag=method.delivery_tag, requeue=True)
            time.sleep(0.2)
            return

        self.control.set_active_jobs(1)
        try:
            result = self.processor.process_job(job, progress_callback=self.publish_progress)
            self.publish_result(result)
            ch.basic_ack(delivery_tag=method.delivery_tag)
        except Mod02Error as mod_err:
            logger.error("Job %s failed [%s]: %s", job.job_id, mod_err.code, mod_err.message)
            self.publish_to_dlq(body, mod_err.code, mod_err.message)
            fail_event = OcrJobResult(
                job_id=job.job_id,
                batch_id=job.batch_id,
                phong_code=job.phong_code,
                hoso_code=job.hoso_code,
                node_id=self.settings.node_id,
                status="FAILED",
                error_code=mod_err.code,
                error_message=mod_err.message,
                documents=[],
                metrics=JobMetrics(total_pages=0, processed_pages=0, elapsed_ms=0, pages_per_min=0.0),
            )
            self.publish_result(fail_event)
            ch.basic_ack(delivery_tag=method.delivery_tag)
        finally:
            self.control.set_active_jobs(0)

    def run_forever(self) -> None:
        self.control.load_persisted_config_if_present()
        self.control.start_heartbeat_loop()

        while not self._stop_event.is_set():
            try:
                self._connection, self._channel = self._connect()
                self._channel.basic_qos(prefetch_count=self.control.active_config.queue_prefetch)
                logger.info(
                    "MOD-02 worker %s connected to RabbitMQ (%s:%s vhost=%s)",
                    self.settings.node_id,
                    self.settings.rabbitmq_host,
                    self.settings.rabbitmq_port,
                    self.settings.rabbitmq_vhost,
                )

                while not self._stop_event.is_set():
                    self._connection.process_data_events(time_limit=0.2)
                    self._drain_control_messages(self._channel)

                    if not self.control.can_accept_new_jobs():
                        time.sleep(1.0)
                        continue

                    item = self._poll_next_priority_job(self._channel)
                    if item is None:
                        time.sleep(0.3)
                        continue

                    method, _props, body = item
                    self._handle_job_message(self._channel, method, body)

            except Exception as exc:
                logger.error("RabbitMQ worker loop error: %s; reconnecting in 5s", exc)
                time.sleep(5.0)
            finally:
                self._close_connection()

        self.control.stop_heartbeat_loop()

    def stop(self) -> None:
        logger.info("Gracefully stopping MOD-02 worker %s (finishing active job if any)...", self.settings.node_id)
        self._stop_event.set()

    def _close_connection(self) -> None:
        try:
            if self._connection is not None and not self._connection.is_closed:
                self._connection.close()
        except Exception:
            pass
        self._connection = None
        self._channel = None

