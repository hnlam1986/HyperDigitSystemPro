"""RustFS S3-compatible storage adapter (boto3) with SHA-256 verification & rollback."""

from __future__ import annotations

import hashlib
import json
import logging
from pathlib import Path
from typing import Any, Protocol

import boto3
from botocore.config import Config as BotoConfig
from botocore.exceptions import BotoCoreError, ClientError

from .config import WorkerSettings
from .errors import ChecksumMismatchError, StorageIOError

logger = logging.getLogger(__name__)


def sha256_bytes(data: bytes) -> str:
    return hashlib.sha256(data).hexdigest()


def sha256_file(path: Path) -> str:
    h = hashlib.sha256()
    with path.open("rb") as f:
        for chunk in iter(lambda: f.read(1024 * 1024), b""):
            h.update(chunk)
    return h.hexdigest()


class StorageClient(Protocol):
    """Protocol abstracting S3-compatible Object Storage (RustFS) for production & tests."""

    def get_json(self, bucket: str, object_key: str) -> dict[str, Any]: ...

    def download_and_verify(
        self,
        bucket: str,
        object_key: str,
        dest_path: Path,
        expected_sha256: str,
        page_no: int,
    ) -> Path: ...

    def upload_file(
        self,
        bucket: str,
        object_key: str,
        local_path: Path,
        content_type: str = "application/octet-stream",
    ) -> str: ...

    def upload_bytes(
        self,
        bucket: str,
        object_key: str,
        data: bytes,
        content_type: str = "application/octet-stream",
    ) -> str: ...

    def delete_objects(self, bucket: str, object_keys: list[str]) -> None: ...


class RustFsS3StorageClient:
    """Production AWS S3-compatible client (boto3, path-style, SigV4) for RustFS."""

    def __init__(self, settings: WorkerSettings) -> None:
        self._client = boto3.client(
            "s3",
            endpoint_url=settings.s3_endpoint_url,
            aws_access_key_id=settings.s3_access_key,
            aws_secret_access_key=settings.s3_secret_key,
            region_name=settings.s3_region,
            verify=settings.s3_verify_ssl,
            config=BotoConfig(
                signature_version="s3v4",
                s3={"addressing_style": "path"},
                max_pool_connections=32,
                retries={"max_attempts": 3, "mode": "standard"},
            ),
        )

    def ensure_buckets(self, buckets: list[str]) -> None:
        for bucket in buckets:
            try:
                self._client.head_bucket(Bucket=bucket)
            except ClientError as exc:
                err_code = str(exc.response.get("Error", {}).get("Code", ""))
                if err_code in ("404", "NoSuchBucket", "NotFound"):
                    try:
                        self._client.create_bucket(Bucket=bucket)
                        logger.info("Created RustFS S3 bucket: %s", bucket)
                    except (ClientError, BotoCoreError) as create_exc:
                        raise StorageIOError(f"Failed creating bucket {bucket}: {create_exc}") from create_exc
                else:
                    raise StorageIOError(f"Failed checking bucket {bucket}: {exc}") from exc
            except BotoCoreError as exc:
                raise StorageIOError(f"Failed connecting to RustFS S3 for bucket {bucket}: {exc}") from exc

    def get_json(self, bucket: str, object_key: str) -> dict[str, Any]:
        body = None
        try:
            response = self._client.get_object(Bucket=bucket, Key=object_key)
            body = response["Body"]
            raw = body.read()
            return json.loads(raw.decode("utf-8-sig"))
        except (ClientError, BotoCoreError, OSError, json.JSONDecodeError) as exc:
            raise StorageIOError(f"Failed reading JSON {bucket}/{object_key}: {exc}") from exc
        finally:
            if body is not None:
                body.close()

    def download_and_verify(
        self,
        bucket: str,
        object_key: str,
        dest_path: Path,
        expected_sha256: str,
        page_no: int,
    ) -> Path:
        dest_path.parent.mkdir(parents=True, exist_ok=True)
        h = hashlib.sha256()
        body = None
        try:
            response = self._client.get_object(Bucket=bucket, Key=object_key)
            body = response["Body"]
            with dest_path.open("wb") as f:
                for chunk in iter(lambda: body.read(262144), b""):
                    h.update(chunk)
                    f.write(chunk)
        except (ClientError, BotoCoreError, OSError) as exc:
            try:
                dest_path.unlink(missing_ok=True)
            except OSError:
                pass
            raise StorageIOError(f"Failed downloading {bucket}/{object_key}: {exc}") from exc
        finally:
            if body is not None:
                body.close()

        actual = h.hexdigest().lower()
        expected = expected_sha256.lower()
        if actual != expected:
            try:
                dest_path.unlink(missing_ok=True)
            except OSError:
                pass
            raise ChecksumMismatchError(
                page_no=page_no,
                object_key=object_key,
                expected=expected,
                actual=actual,
            )
        return dest_path

    def upload_file(
        self,
        bucket: str,
        object_key: str,
        local_path: Path,
        content_type: str = "application/octet-stream",
    ) -> str:
        try:
            file_size = local_path.stat().st_size
            if file_size <= 20 * 1024 * 1024:
                # Single-pass read + SHA-256 + direct put_object (eliminates double disk read & s3transfer overhead)
                data = local_path.read_bytes()
                digest = sha256_bytes(data)
                self._client.put_object(
                    Bucket=bucket,
                    Key=object_key,
                    Body=data,
                    ContentType=content_type,
                    Metadata={"sha256": digest},
                )
                return digest

            digest = sha256_file(local_path)
            self._client.upload_file(
                str(local_path),
                bucket,
                object_key,
                ExtraArgs={
                    "ContentType": content_type,
                    "Metadata": {"sha256": digest},
                },
            )
            return digest
        except (ClientError, BotoCoreError, OSError) as exc:
            raise StorageIOError(f"Failed uploading {bucket}/{object_key}: {exc}") from exc

    def upload_bytes(
        self,
        bucket: str,
        object_key: str,
        data: bytes,
        content_type: str = "application/octet-stream",
    ) -> str:
        digest = sha256_bytes(data)
        try:
            self._client.put_object(
                Bucket=bucket,
                Key=object_key,
                Body=data,
                ContentType=content_type,
                Metadata={"sha256": digest},
            )
            return digest
        except (ClientError, BotoCoreError, OSError) as exc:
            raise StorageIOError(f"Failed uploading bytes to {bucket}/{object_key}: {exc}") from exc

    def delete_objects(self, bucket: str, object_keys: list[str]) -> None:
        for key in object_keys:
            try:
                self._client.delete_object(Bucket=bucket, Key=key)
                logger.info("Rolled back partial upload %s/%s", bucket, key)
            except Exception as exc:
                logger.warning("Failed deleting %s/%s during rollback: %s", bucket, key, exc)
