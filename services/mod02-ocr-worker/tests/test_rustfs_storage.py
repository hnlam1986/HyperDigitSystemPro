"""Unit tests for RustFsS3StorageClient (boto3 path-style SigV4) using botocore Stubber."""

from __future__ import annotations

import io
import json
from pathlib import Path

import pytest
from botocore.response import StreamingBody
from botocore.stub import Stubber

from mod02_worker.config import WorkerSettings
from mod02_worker.errors import ChecksumMismatchError
from mod02_worker.storage import RustFsS3StorageClient, sha256_bytes


def _make_client() -> RustFsS3StorageClient:
    settings = WorkerSettings(
        S3_ENDPOINT_URL="http://10.10.10.7:9002",
        S3_ACCESS_KEY="rustfsadmin",
        S3_SECRET_KEY="rustfssecret",
        S3_REGION="us-east-1",
    )
    return RustFsS3StorageClient(settings)


def test_rustfs_client_config_uses_path_style_and_sigv4() -> None:
    storage = _make_client()
    assert storage._client.meta.endpoint_url == "http://10.10.10.7:9002"
    assert storage._client.meta.config.signature_version == "s3v4"
    assert storage._client.meta.config.s3["addressing_style"] == "path"


def test_rustfs_ensure_buckets_creates_missing_bucket() -> None:
    storage = _make_client()
    with Stubber(storage._client) as stubber:
        stubber.add_client_error("head_bucket", service_error_code="404", expected_params={"Bucket": "raw-scan"})
        stubber.add_response("create_bucket", {}, expected_params={"Bucket": "raw-scan"})
        stubber.add_response("head_bucket", {}, expected_params={"Bucket": "pdfa-clean"})
        storage.ensure_buckets(["raw-scan", "pdfa-clean"])


def test_rustfs_get_json_upload_bytes_and_delete_objects() -> None:
    storage = _make_client()
    payload = {"batch_id": "B001", "pages": []}
    raw_bytes = json.dumps(payload).encode("utf-8")

    with Stubber(storage._client) as stubber:
        stubber.add_response(
            "get_object",
            {"Body": StreamingBody(io.BytesIO(raw_bytes), len(raw_bytes))},
            expected_params={"Bucket": "raw-scan", "Key": "P01/B001/manifest.json"},
        )
        loaded = storage.get_json("raw-scan", "P01/B001/manifest.json")
        assert loaded == payload

        expected_sha = sha256_bytes(raw_bytes)
        stubber.add_response(
            "put_object",
            {"ETag": '"etag-1"'},
            expected_params={
                "Bucket": "pdfa-clean",
                "Key": "P01/HS01/0000001.ocr.json",
                "Body": raw_bytes,
                "ContentType": "application/json; charset=utf-8",
                "Metadata": {"sha256": expected_sha},
            },
        )
        digest = storage.upload_bytes(
            "pdfa-clean",
            "P01/HS01/0000001.ocr.json",
            raw_bytes,
            content_type="application/json; charset=utf-8",
        )
        assert digest == expected_sha

        stubber.add_response(
            "delete_object",
            {},
            expected_params={"Bucket": "pdfa-clean", "Key": "P01/HS01/0000001.ocr.json"},
        )
        storage.delete_objects("pdfa-clean", ["P01/HS01/0000001.ocr.json"])


def test_rustfs_download_and_verify_detects_checksum_mismatch(tmp_path: Path) -> None:
    storage = _make_client()
    dest = tmp_path / "page1.tif"
    corrupted = b"corrupted-image-bytes"

    with Stubber(storage._client) as stubber:
        stubber.add_response(
            "get_object",
            {"Body": StreamingBody(io.BytesIO(corrupted), len(corrupted))},
            expected_params={"Bucket": "raw-scan", "Key": "P01/B01/0001.tif"},
        )
        with pytest.raises(ChecksumMismatchError):
            storage.download_and_verify("raw-scan", "P01/B01/0001.tif", dest, "a" * 64, page_no=1)
    assert not dest.exists()

