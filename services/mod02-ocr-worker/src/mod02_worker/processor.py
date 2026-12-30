"""End-to-end BatchJobProcessor orchestrating MOD-02 workflow with SHA-256, MRC, veraPDF & CANCEL_JOB."""

from __future__ import annotations

import logging
import shutil
import time
from pathlib import Path

import httpx
from pydantic import ValidationError

from .config import WorkerSettings
from .control import ControlPlane
from .errors import (
    ErrorCodes,
    JobCancelledError,
    ManifestValidationError,
    Mod02Error,
    VeraPdfValidationError,
    WarningCodes,
)
from .models import (
    BatchManifest,
    DocumentResultSummary,
    JobMetrics,
    OcrDocumentDetail,
    OcrJobInbound,
    OcrJobResult,
    OcrPageDetail,
)
from .pipeline.metadata import MetadataExtractor
from .pipeline.mrc_pdfa import AdaptiveMrcPdfaBuilder
from .pipeline.ocr_engine import MultilingualOcrPipeline
from .pipeline.splitter import ThreeTierDocumentSplitter
from .pipeline.verapdf import PdfaValidator
from .storage import StorageClient

logger = logging.getLogger(__name__)


class BatchJobProcessor:
    """Processes one MOD-02 Batch/Hồ sơ job from raw-scan into pdfa-clean artifacts."""

    def __init__(
        self,
        settings: WorkerSettings,
        storage: StorageClient,
        control: ControlPlane,
        ocr_pipeline: MultilingualOcrPipeline,
        splitter: ThreeTierDocumentSplitter,
        metadata_extractor: MetadataExtractor,
        pdfa_builder: AdaptiveMrcPdfaBuilder,
        pdfa_validator: PdfaValidator,
        http_client: httpx.Client | None = None,
    ) -> None:
        self.settings = settings
        self.storage = storage
        self.control = control
        self.ocr_pipeline = ocr_pipeline
        self.splitter = splitter
        self.metadata_extractor = metadata_extractor
        self.pdfa_builder = pdfa_builder
        self.pdfa_validator = pdfa_validator
        self._http = http_client

    def _check_cancel(self, job_id: str) -> None:
        cancelled, reason = self.control.is_job_cancelled(job_id)
        if cancelled:
            raise JobCancelledError(job_id=job_id, reason=reason)

    def process_job(self, job: OcrJobInbound) -> OcrJobResult:
        started = time.perf_counter()
        job_dir = self.settings.nvme_tmp_dir / job.job_id
        job_dir.mkdir(parents=True, exist_ok=True)

        uploaded_clean_keys: list[str] = []
        total_pages = 0
        processed_pages = 0

        try:
            self._check_cancel(job.job_id)

            # 1. Fetch & validate manifest.json from raw-scan
            raw_manifest = self.storage.get_json(self.settings.s3_bucket_raw, job.manifest_key)
            try:
                manifest = BatchManifest.model_validate(raw_manifest)
            except ValidationError as exc:
                raise ManifestValidationError(f"Invalid manifest {job.manifest_key}: {exc}") from exc

            pages_sorted = sorted(manifest.pages, key=lambda p: p.page_no)
            total_pages = len(pages_sorted)

            # 2. Download images, verify SHA-256 & run OCR page by page (with per-page CANCEL_JOB check)
            local_images: list[Path] = []
            ocr_pages: list[OcrPageDetail] = []

            for idx, page in enumerate(pages_sorted):
                self._check_cancel(job.job_id)

                ext = Path(page.object_key).suffix or ".tif"
                local_img = job_dir / f"page_{page.page_no:05d}{ext}"
                self.storage.download_and_verify(
                    bucket=self.settings.s3_bucket_raw,
                    object_key=page.object_key,
                    dest_path=local_img,
                    expected_sha256=page.sha256,
                    page_no=page.page_no,
                )
                local_images.append(local_img)

                page_dpi = page.dpi or manifest.dpi
                ocr_detail = self.ocr_pipeline.process_page(
                    image_path=local_img,
                    page_no=page.page_no,
                    doc_page_index=idx + 1,
                    dpi=page_dpi,
                    languages=job.languages,
                )
                ocr_pages.append(ocr_detail)
                processed_pages += 1

            # 3. 3-Tier Automatic Document Splitting
            self._check_cancel(job.job_id)
            segments = self.splitter.split_batch(pages_sorted, ocr_pages, local_images)

            # 4. Build adaptive MRC PDF/A-2b, validate via veraPDF (+1x ICC sRGB fallback), upload to pdfa-clean
            doc_summaries: list[DocumentResultSummary] = []

            for doc_idx, seg in enumerate(segments, start=1):
                self._check_cancel(job.job_id)

                doc_seq = f"{doc_idx:07d}"
                document_id = f"{job.hoso_code}.{doc_seq}"

                seg_manifest_pages = pages_sorted[seg.start_index : seg.end_index + 1]
                seg_images = local_images[seg.start_index : seg.end_index + 1]
                seg_ocr_pages = [
                    ocr_pages[i].model_copy(update={"doc_page_index": local_i})
                    for local_i, i in enumerate(range(seg.start_index, seg.end_index + 1), start=1)
                ]
                seg_paper_sizes = [p.paper_size for p in seg_manifest_pages]

                # Extract 5 snake_case suggested_fields + normalized field_boxes
                suggested_fields, field_boxes = self.metadata_extractor.extract(seg_ocr_pages)

                # Build adaptive MRC PDF/A-2b
                local_pdf = job_dir / f"{doc_seq}.pdf"
                build_res = self.pdfa_builder.build_mrc_pdfa(
                    image_paths=seg_images,
                    ocr_pages=seg_ocr_pages,
                    paper_sizes=seg_paper_sizes,
                    output_pdf_path=local_pdf,
                    target_max_kb=job.target_max_kb,
                )

                # Mandatory veraPDF CLI profile 2b validation + 1x ICC sRGB fallback
                pdfa_valid = True
                verapdf_warnings: list[str] = []
                if not self.pdfa_validator.is_available() and not self.settings.verapdf_required:
                    logger.warning(
                        "veraPDF CLI unavailable and VERAPDF_REQUIRED=false (dev mode); skipping validation for %s",
                        document_id,
                    )
                    pdfa_valid = False
                    verapdf_warnings.append(WarningCodes.VERAPDF_SKIPPED_DEV_WARN)
                else:
                    val_res = self.pdfa_validator.validate(local_pdf)
                    if not val_res.is_valid:
                        logger.warning(
                            "veraPDF primary validation failed for %s (%s); retrying 1x non-MRC ICC sRGB fallback",
                            document_id,
                            val_res.summary,
                        )
                        build_res = self.pdfa_builder.build_fallback_icc_pdfa(
                            image_paths=seg_images,
                            ocr_pages=seg_ocr_pages,
                            paper_sizes=seg_paper_sizes,
                            output_pdf_path=local_pdf,
                            target_max_kb=job.target_max_kb,
                        )
                        val_res = self.pdfa_validator.validate(local_pdf)
                        if not val_res.is_valid:
                            raise VeraPdfValidationError(
                                f"veraPDF profile 2b failed after fallback for {document_id}: {val_res.summary}"
                            )

                # Assemble detailed OCR JSON artifact
                full_text_utf8 = "\n\n".join(
                    "\n".join(line.text for line in p.lines) for p in seg_ocr_pages
                ).strip()
                langs_detected = sorted({p.language for p in seg_ocr_pages if p.language})
                ocr_doc_detail = OcrDocumentDetail(
                    job_id=job.job_id,
                    document_id=document_id,
                    doc_seq=doc_seq,
                    page_range=[seg.page_numbers[0], seg.page_numbers[-1]],
                    split_confidence=seg.split_confidence,
                    low_confidence_flag=seg.low_confidence_flag,
                    languages_detected=langs_detected,
                    full_text_utf8=full_text_utf8,
                    suggested_fields=suggested_fields,
                    field_boxes=field_boxes,
                    pages=seg_ocr_pages,
                )

                # Upload PDF/A-2b and OCR JSON to pdfa-clean/{phong_code}/{hoso_code}/{doc_seq}.{pdf|ocr.json}
                pdf_key = f"{job.phong_code}/{job.hoso_code}/{doc_seq}.pdf"
                ocr_json_key = f"{job.phong_code}/{job.hoso_code}/{doc_seq}.ocr.json"

                self._check_cancel(job.job_id)
                pdf_sha256 = self.storage.upload_file(
                    bucket=self.settings.s3_bucket_clean,
                    object_key=pdf_key,
                    local_path=local_pdf,
                    content_type="application/pdf",
                )
                uploaded_clean_keys.append(pdf_key)

                ocr_json_bytes = ocr_doc_detail.model_dump_json(indent=None).encode("utf-8")
                ocr_json_sha256 = self.storage.upload_bytes(
                    bucket=self.settings.s3_bucket_clean,
                    object_key=ocr_json_key,
                    data=ocr_json_bytes,
                    content_type="application/json; charset=utf-8",
                )
                uploaded_clean_keys.append(ocr_json_key)

                doc_warnings = list(build_res.warnings) + verapdf_warnings
                if seg.low_confidence_flag:
                    doc_warnings.append(WarningCodes.LOW_SPLIT_CONFIDENCE_WARN)

                doc_summaries.append(
                    DocumentResultSummary(
                        document_id=document_id,
                        doc_seq=doc_seq,
                        page_range=[seg.page_numbers[0], seg.page_numbers[-1]],
                        pdfa_object_key=pdf_key,
                        pdfa_sha256=pdf_sha256,
                        ocr_json_key=ocr_json_key,
                        ocr_json_sha256=ocr_json_sha256,
                        pdfa_valid=pdfa_valid,
                        avg_page_size_kb=build_res.avg_page_size_kb,
                        split_confidence=seg.split_confidence,
                        low_confidence_flag=seg.low_confidence_flag,
                        warnings=doc_warnings,
                        suggested_fields=suggested_fields,
                    )
                )

            metrics = self._compute_metrics(total_pages, processed_pages, started)
            self.control.update_throughput(metrics.pages_per_min)

            result = OcrJobResult(
                job_id=job.job_id,
                batch_id=job.batch_id,
                phong_code=job.phong_code,
                hoso_code=job.hoso_code,
                node_id=self.settings.node_id,
                status="COMPLETED",
                documents=doc_summaries,
                metrics=metrics,
            )
            self._deliver_optional_webhook(job.callback_url, result)
            return result

        except JobCancelledError as cancel_exc:
            logger.info("Job %s cancelled cleanly: %s", job.job_id, cancel_exc.reason)
            if uploaded_clean_keys:
                self.storage.delete_objects(self.settings.s3_bucket_clean, uploaded_clean_keys)
            metrics = self._compute_metrics(total_pages, processed_pages, started)
            result = OcrJobResult(
                job_id=job.job_id,
                batch_id=job.batch_id,
                phong_code=job.phong_code,
                hoso_code=job.hoso_code,
                node_id=self.settings.node_id,
                status="CANCELLED",
                error_code=None,
                error_message=cancel_exc.reason,
                documents=[],
                metrics=metrics,
            )
            self._deliver_optional_webhook(job.callback_url, result)
            return result

        except Mod02Error:
            if uploaded_clean_keys:
                self.storage.delete_objects(self.settings.s3_bucket_clean, uploaded_clean_keys)
            raise

        except Exception as exc:
            if uploaded_clean_keys:
                self.storage.delete_objects(self.settings.s3_bucket_clean, uploaded_clean_keys)
            raise Mod02Error(ErrorCodes.ERR_OCR_RUNTIME, f"Unhandled MOD-02 error: {exc}") from exc

        finally:
            self._cleanup_nvme_dir(job_dir)

    @staticmethod
    def _compute_metrics(total_pages: int, processed_pages: int, started: float) -> JobMetrics:
        elapsed_sec = max(0.001, time.perf_counter() - started)
        elapsed_ms = int(elapsed_sec * 1000)
        ppm = round((processed_pages / elapsed_sec) * 60.0, 2) if processed_pages > 0 else 0.0
        return JobMetrics(
            total_pages=total_pages,
            processed_pages=processed_pages,
            elapsed_ms=elapsed_ms,
            pages_per_min=ppm,
        )

    @staticmethod
    def _cleanup_nvme_dir(job_dir: Path) -> None:
        try:
            if job_dir.exists():
                shutil.rmtree(job_dir, ignore_errors=True)
        except Exception as exc:
            logger.warning("Failed cleaning NVMe temp dir %s: %s", job_dir, exc)

    def _deliver_optional_webhook(self, callback_url: str | None, result: OcrJobResult) -> None:
        if not callback_url:
            return
        try:
            payload = result.model_dump(mode="json")
            if self._http is not None:
                resp = self._http.post(callback_url, json=payload, timeout=self.settings.callback_timeout_sec)
            else:
                resp = httpx.post(callback_url, json=payload, timeout=self.settings.callback_timeout_sec)
            resp.raise_for_status()
        except Exception as exc:
            logger.warning("Optional REST callback %s failed (non-fatal): %s", callback_url, exc)

