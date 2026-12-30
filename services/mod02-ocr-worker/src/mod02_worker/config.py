"""Configuration and Redis/RabbitMQ namespace conventions for MOD-02."""

from __future__ import annotations

from pathlib import Path
from pydantic import Field
from pydantic_settings import BaseSettings, SettingsConfigDict


class WorkerSettings(BaseSettings):
    """Environment-driven settings compatible with air-gapped LAN & dev/staging."""

    model_config = SettingsConfigDict(env_file=".env", env_file_encoding="utf-8", extra="ignore")

    # Node identity & local NVMe scratch
    node_id: str = Field(default="ocr-node-01", alias="NODE_ID")
    nvme_tmp_dir: Path = Field(default=Path("/var/tmp/ocr-nvme"), alias="NVME_TMP_DIR")
    models_dir: Path = Field(default=Path("/opt/mod02/models"), alias="MODELS_DIR")
    timezone: str = Field(default="Asia/Ho_Chi_Minh", alias="TZ")

    # Initial runtime resource configuration (hot-reloadable via MOD-03/MOD-08)
    ocr_processes: int = Field(default=4, alias="OCR_PROCESSES", ge=1)
    cpu_cores_affinity: str = Field(default="0-3", alias="CPU_CORES_AFFINITY")
    queue_prefetch: int = Field(default=4, alias="QUEUE_PREFETCH", ge=1)
    schedule_window: str = Field(default="00:00-23:59", alias="SCHEDULE_WINDOW")
    accept_new_jobs: bool = Field(default=True, alias="ACCEPT_NEW_JOBS")

    # Heartbeat intervals
    heartbeat_interval_sec: int = Field(default=10, alias="HEARTBEAT_INTERVAL_SEC", ge=1)
    heartbeat_ttl_sec: int = Field(default=30, alias="HEARTBEAT_TTL_SEC", ge=5)

    # RustFS Object Storage (S3-Compatible — Apache 2.0)
    # Staging ubuntusrv: http://10.10.10.7:9002 (Console :9001/rustfs/console/)
    # Production dedicated node: http://10.10.10.11:9000
    s3_endpoint_url: str = Field(default="http://localhost:9002", alias="S3_ENDPOINT_URL")
    s3_access_key: str = Field(default="rustfsadmin", alias="S3_ACCESS_KEY")
    s3_secret_key: str = Field(default="rustfsadmin", alias="S3_SECRET_KEY")
    s3_region: str = Field(default="us-east-1", alias="S3_REGION")
    s3_verify_ssl: bool = Field(default=False, alias="S3_VERIFY_SSL")
    s3_bucket_raw: str = Field(default="raw-scan", alias="S3_BUCKET_RAW")
    s3_bucket_clean: str = Field(default="pdfa-clean", alias="S3_BUCKET_CLEAN")

    # RabbitMQ (compatible with 3.13 & 4.x)
    rabbitmq_host: str = Field(default="localhost", alias="RABBITMQ_HOST")
    rabbitmq_port: int = Field(default=5672, alias="RABBITMQ_PORT")
    rabbitmq_user: str = Field(default="admin", alias="RABBITMQ_USER")
    rabbitmq_password: str = Field(default="admin", alias="RABBITMQ_PASSWORD")
    rabbitmq_vhost: str = Field(default="/hyperbpo", alias="RABBITMQ_VHOST")
    rabbitmq_dlq_ttl_ms: int = Field(default=604_800_000, alias="RABBITMQ_DLQ_TTL_MS")

    # Exchanges & Queues (SRS v3.3 / SAD v1.0)
    exchange_jobs: str = Field(default="ocr.jobs.direct", alias="EXCHANGE_JOBS")
    exchange_dlx: str = Field(default="ocr.jobs.dlx", alias="EXCHANGE_DLX")
    exchange_control: str = Field(default="ops.control.topic", alias="EXCHANGE_CONTROL")
    exchange_events: str = Field(default="ops.events.topic", alias="EXCHANGE_EVENTS")
    queue_high: str = Field(default="ocr.queue.high", alias="QUEUE_HIGH")
    queue_normal: str = Field(default="ocr.queue.normal", alias="QUEUE_NORMAL")
    queue_low: str = Field(default="ocr.queue.low", alias="QUEUE_LOW")
    queue_dlq: str = Field(default="ocr.queue.dlq", alias="QUEUE_DLQ")
    queue_results: str = Field(default="ocr.results", alias="QUEUE_RESULTS")

    # Redis (AOF + noeviction)
    redis_host: str = Field(default="localhost", alias="REDIS_HOST")
    redis_port: int = Field(default=6379, alias="REDIS_PORT")
    redis_password: str | None = Field(default=None, alias="REDIS_PASSWORD")
    redis_db: int = Field(default=0, alias="REDIS_DB")

    # OCR / Split / MRC / veraPDF settings
    split_low_confidence_threshold: float = Field(default=0.95, alias="SPLIT_LOW_CONFIDENCE_THRESHOLD")
    verapdf_cli_path: str = Field(default="verapdf", alias="VERAPDF_CLI_PATH")
    verapdf_profile: str = Field(default="2b", alias="VERAPDF_PROFILE")
    verapdf_timeout_sec: int = Field(default=60, alias="VERAPDF_TIMEOUT_SEC", ge=5)
    verapdf_required: bool = Field(default=True, alias="VERAPDF_REQUIRED")
    default_target_max_kb: int = Field(default=200, alias="DEFAULT_TARGET_MAX_KB", ge=50)
    callback_timeout_sec: float = Field(default=15.0, alias="CALLBACK_TIMEOUT_SEC")
    unicode_font_path: str | None = Field(default=None, alias="UNICODE_FONT_PATH")

    # Standardized Redis key helpers
    def redis_heartbeat_key(self, node_id: str | None = None) -> str:
        return f"mod02:worker:{node_id or self.node_id}:heartbeat"

    def redis_config_key(self, node_id: str | None = None) -> str:
        return f"mod02:worker:{node_id or self.node_id}:config"

    @staticmethod
    def redis_cancel_key(job_id: str) -> str:
        return f"mod02:job:{job_id}:cancel"

    # Standardized RabbitMQ control routing key helpers
    def rk_worker_config(self, node_id: str | None = None) -> str:
        return f"worker.config.{node_id or self.node_id}"

    def rk_worker_ack(self, node_id: str | None = None) -> str:
        return f"worker.ack.{node_id or self.node_id}"

    def rk_worker_alert(self, node_id: str | None = None) -> str:
        return f"worker.alert.{node_id or self.node_id}"

