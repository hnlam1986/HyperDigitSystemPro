"""Domain errors and standardized DLQ/Warning codes for MOD-02."""

from __future__ import annotations


class ErrorCodes:
    ERR_MANIFEST_INVALID = "ERR_MANIFEST_INVALID"
    ERR_CHECKSUM_MISMATCH = "ERR_CHECKSUM_MISMATCH"
    ERR_VERAPDF_FAILED = "ERR_VERAPDF_FAILED"
    ERR_STORAGE_IO = "ERR_STORAGE_IO"
    ERR_OCR_RUNTIME = "ERR_OCR_RUNTIME"


class WarningCodes:
    SIZE_EXCEEDED_WARN = "SIZE_EXCEEDED_WARN"
    LOW_SPLIT_CONFIDENCE_WARN = "LOW_SPLIT_CONFIDENCE_WARN"
    CONFIG_CLAMPED_WARN = "CONFIG_CLAMPED_WARN"
    VERAPDF_SKIPPED_DEV_WARN = "VERAPDF_SKIPPED_DEV_WARN"


class Mod02Error(Exception):
    """Base error carrying a standardized DLQ error code."""

    def __init__(self, code: str, message: str) -> None:
        super().__init__(message)
        self.code = code
        self.message = message


class ManifestValidationError(Mod02Error):
    def __init__(self, message: str) -> None:
        super().__init__(ErrorCodes.ERR_MANIFEST_INVALID, message)


class ChecksumMismatchError(Mod02Error):
    def __init__(self, page_no: int, object_key: str, expected: str, actual: str) -> None:
        msg = (
            f"SHA-256 mismatch at page {page_no} ({object_key}): "
            f"expected={expected}, actual={actual}"
        )
        super().__init__(ErrorCodes.ERR_CHECKSUM_MISMATCH, msg)


class VeraPdfValidationError(Mod02Error):
    def __init__(self, message: str) -> None:
        super().__init__(ErrorCodes.ERR_VERAPDF_FAILED, message)


class StorageIOError(Mod02Error):
    def __init__(self, message: str) -> None:
        super().__init__(ErrorCodes.ERR_STORAGE_IO, message)


class JobCancelledError(Exception):
    """Raised when mod02:job:{job_id}:cancel is detected before processing the next page."""

    def __init__(self, job_id: str, reason: str | None = None) -> None:
        self.job_id = job_id
        self.reason = reason or "Cancelled via Redis CANCEL_JOB flag"
        super().__init__(f"Job {job_id} cancelled: {self.reason}")

