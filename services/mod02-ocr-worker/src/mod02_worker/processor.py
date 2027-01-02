"""End-to-end BatchJobProcessor orchestrating MOD-02 workflow with SHA-256, MRC, veraPDF & CANCEL_JOB."""

from __future__ import annotations

import logging
import shutil
import threading
import time
from concurrent.futures import ThreadPoolExecutor, as_completed
from datetime import datetime, timezone
from pathlib import Path
from typing import Any, Callable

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
from .pipeline.splitter import DocumentSegment, ThreeTierDocumentSplitter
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

    def process_job(
        self,
        job: OcrJobInbound,
        progress_callback: Callable[[dict[str, Any]], None] | None = None,
    ) -> OcrJobResult:
        started = time.perf_counter()
        job_dir = self.settings.nvme_tmp_dir / job.job_id
        job_dir.mkdir(parents=True, exist_ok=True)

        uploaded_clean_keys: list[str] = []
        uploaded_lock = threading.Lock()
        total_pages = 0
        processed_pages = 0
        max_workers = max(1, int(self.control.active_config.max_processes))

        def _emit_progress(
            stage: str,
            done_pages: int,
            total: int,
            stage_done: int | None = None,
            stage_total: int | None = None,
            stage_unit: str = "trang",
        ) -> None:
            if progress_callback is None:
                return
            elapsed_ms_now = max(1, int((time.perf_counter() - started) * 1000))
            ppm = round((done_pages / (elapsed_ms_now / 60000.0)), 2) if done_pages > 0 else 0.0
            if ppm > 0:
                self.control.update_throughput(ppm)
            eff_stage_done = done_pages if stage_done is None else stage_done
            eff_stage_total = total if stage_total is None else stage_total
            try:
                progress_callback(
                    {
                        "job_id": job.job_id,
                        "batch_id": job.batch_id,
                        "phong_code": job.phong_code,
                        "hoso_code": job.hoso_code,
                        "node_id": self.settings.node_id,
                        "status": "PROCESSING",
                        "stage": stage,
                        "stage_done": eff_stage_done,
                        "stage_total": eff_stage_total,
                        "stage_unit": stage_unit,
                        "completed_at": datetime.now(timezone.utc).isoformat(),
                        "documents": [],
                        "metrics": {
                            "total_pages": total,
                            "processed_pages": done_pages,
                            "elapsed_ms": elapsed_ms_now,
                            "pages_per_min": ppm,
                        },
                    }
                )
            except Exception:
                pass

        try:
            self._check_cancel(job.job_id)

            # 1. Fetch & validate manifest.json from raw-scan
            raw_manifest = self.storage.get_json(self.settings.s3_bucket_raw, job.manifest_key)
            try:
                manifest = BatchManifest.model_validate(raw_manifest)
            except ValidationError as exc:
                raise ManifestValidationError(f"Invalid manifest {job.manifest_key}: {exc}") from exc

            pages_sorted = sorted(manifest.pages, key=lambda p: p.page_no)
            if job.sync_mode == "REPLACE_DOC" and job.replace_targets:
                needed_pages = {
                    pno
                    for t in job.replace_targets
                    for pno in range(t.page_start, t.page_end + 1)
                }
                pages_sorted = [p for p in pages_sorted if p.page_no in needed_pages]
                if not pages_sorted:
                    raise ManifestValidationError(
                        f"Manifest {job.manifest_key} does not contain any target pages for REPLACE_DOC"
                    )
            elif job.sync_mode == "SMART_SYNC":
                needed_pages = {
                    pno
                    for t in job.replace_targets
                    for pno in range(t.page_start, t.page_end + 1)
                } | set(job.append_pages)
                if needed_pages:
                    pages_sorted = [p for p in pages_sorted if p.page_no in needed_pages]
                if not pages_sorted:
                    raise ManifestValidationError(
                        f"Manifest {job.manifest_key} does not contain any target/append pages for SMART_SYNC"
                    )
            total_pages = len(pages_sorted)
            _emit_progress("OCR", 0, total_pages)
            report_step = max(1, min(10, total_pages // 10)) if total_pages >= 10 else 1
            last_report_ts = time.perf_counter()

            # 2. Download images, verify SHA-256 & run OCR in parallel (with per-page CANCEL_JOB check)
            def _process_single_page(idx_and_page: tuple[int, Any]) -> tuple[int, Path, OcrPageDetail]:
                idx, page = idx_and_page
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
                page_dpi = page.dpi or manifest.dpi
                ocr_detail = self.ocr_pipeline.process_page(
                    image_path=local_img,
                    page_no=page.page_no,
                    doc_page_index=idx + 1,
                    dpi=page_dpi,
                    languages=job.languages,
                )
                return idx, local_img, ocr_detail

            page_workers = min(max_workers, max(1, total_pages))
            if page_workers > 1:
                with ThreadPoolExecutor(max_workers=page_workers, thread_name_prefix="mod02-ocr") as pool:
                    futures = [
                        pool.submit(_process_single_page, (idx, page))
                        for idx, page in enumerate(pages_sorted)
                    ]
                    page_results: list[tuple[int, Path, OcrPageDetail]] = []
                    try:
                        for fut in as_completed(futures):
                            page_results.append(fut.result())
                            processed_pages += 1
                            now_ts = time.perf_counter()
                            if (
                                processed_pages % report_step == 0
                                or processed_pages == total_pages
                                or (now_ts - last_report_ts) >= 2.5
                            ):
                                _emit_progress("OCR", processed_pages, total_pages)
                                last_report_ts = now_ts
                    except Exception:
                        for fut in futures:
                            fut.cancel()
                        raise
                page_results.sort(key=lambda item: item[0])
                local_images = [item[1] for item in page_results]
                ocr_pages = [item[2] for item in page_results]
            else:
                local_images = []
                ocr_pages = []
                for idx, page in enumerate(pages_sorted):
                    _, local_img, ocr_detail = _process_single_page((idx, page))
                    local_images.append(local_img)
                    ocr_pages.append(ocr_detail)
                    processed_pages += 1
                    _emit_progress("OCR", processed_pages, total_pages)

            t_ocr_done = time.perf_counter()
            # 3. 3-Tier Automatic Document Splitting & Metadata Extraction (or direct REPLACE_DOC assembly)
            self._check_cancel(job.job_id)
            _emit_progress("SPLIT + Metadata", processed_pages, total_pages, 0, total_pages, "trang")
            prepared_docs: list[dict[str, Any]] = []

            if job.sync_mode == "SMART_SYNC" or (job.sync_mode == "REPLACE_DOC" and job.replace_targets):
                by_page_no = {
                    pages_sorted[i].page_no: (pages_sorted[i], local_images[i], ocr_pages[i])
                    for i in range(len(pages_sorted))
                }
                sort_cursor = 0
                for target in job.replace_targets:
                    self._check_cancel(job.job_id)
                    sort_cursor += 1
                    t_entries = [
                        by_page_no[pno]
                        for pno in range(target.page_start, target.page_end + 1)
                        if pno in by_page_no
                    ]
                    if not t_entries:
                        raise ManifestValidationError(
                            f"Missing pages {target.page_start}-{target.page_end} for {job.sync_mode} target {target.document_id}"
                        )
                    seg_manifest_pages = [e[0] for e in t_entries]
                    seg_images = [e[1] for e in t_entries]
                    seg_ocr_pages = [
                        e[2].model_copy(update={"doc_page_index": local_i})
                        for local_i, e in enumerate(t_entries, start=1)
                    ]
                    seg_paper_sizes = [p.paper_size for p in seg_manifest_pages]
                    seg = DocumentSegment(
                        start_index=0,
                        end_index=len(t_entries) - 1,
                        page_numbers=[p.page_no for p in seg_manifest_pages],
                        split_confidence=1.0,
                        low_confidence_flag=False,
                        signals=["replace_doc_target"],
                    )
                    suggested_fields, field_boxes = self.metadata_extractor.extract(seg_ocr_pages)
                    prepared_docs.append(
                        {
                            "doc_idx": sort_cursor,
                            "seg": seg,
                            "doc_seq": target.doc_seq,
                            "document_id": target.document_id,
                            "custom_pdf_key": target.pdfa_object_key,
                            "custom_ocr_key": target.ocr_json_key,
                            "is_overwrite_existing": True,
                            "seg_images": seg_images,
                            "seg_ocr_pages": seg_ocr_pages,
                            "seg_paper_sizes": seg_paper_sizes,
                            "suggested_fields": suggested_fields,
                            "field_boxes": field_boxes,
                        }
                    )

                if job.sync_mode == "SMART_SYNC" and job.append_pages:
                    append_page_set = set(job.append_pages)
                    append_indices = [
                        i for i, p in enumerate(pages_sorted) if p.page_no in append_page_set
                    ]
                    if append_indices:
                        app_manifest = [pages_sorted[i] for i in append_indices]
                        app_images = [local_images[i] for i in append_indices]
                        app_ocr = [ocr_pages[i] for i in append_indices]
                        app_segments = self.splitter.split_batch(
                            app_manifest,
                            app_ocr,
                            app_images,
                            respect_mod01_boundaries=manifest.respect_mod01_boundaries,
                        )
                        seq_offset = job.doc_seq_offset
                        for local_idx, seg in enumerate(app_segments, start=1):
                            self._check_cancel(job.job_id)
                            sort_cursor += 1
                            doc_num = seq_offset + local_idx
                            doc_seq = f"{doc_num:07d}"
                            document_id = f"{job.hoso_code}.{doc_seq}"
                            seg_manifest_pages = app_manifest[seg.start_index : seg.end_index + 1]
                            seg_images = app_images[seg.start_index : seg.end_index + 1]
                            seg_ocr_pages = [
                                app_ocr[i].model_copy(update={"doc_page_index": local_i})
                                for local_i, i in enumerate(range(seg.start_index, seg.end_index + 1), start=1)
                            ]
                            seg_paper_sizes = [p.paper_size for p in seg_manifest_pages]
                            suggested_fields, field_boxes = self.metadata_extractor.extract(seg_ocr_pages)
                            prepared_docs.append(
                                {
                                    "doc_idx": sort_cursor,
                                    "seg": seg,
                                    "doc_seq": doc_seq,
                                    "document_id": document_id,
                                    "is_overwrite_existing": False,
                                    "seg_images": seg_images,
                                    "seg_ocr_pages": seg_ocr_pages,
                                    "seg_paper_sizes": seg_paper_sizes,
                                    "suggested_fields": suggested_fields,
                                    "field_boxes": field_boxes,
                                }
                            )

                total_docs = len(prepared_docs)
                _emit_progress("SPLIT + Metadata", processed_pages, total_pages, total_docs, total_docs, "file")
            else:
                segments = self.splitter.split_batch(
                    pages_sorted,
                    ocr_pages,
                    local_images,
                    respect_mod01_boundaries=manifest.respect_mod01_boundaries,
                )
                total_docs = len(segments)
                _emit_progress("SPLIT + Metadata", processed_pages, total_pages, 0, total_docs, "file")
                seq_offset = job.doc_seq_offset if job.sync_mode == "APPEND" else 0
                for local_idx, seg in enumerate(segments, start=1):
                    self._check_cancel(job.job_id)
                    doc_idx = seq_offset + local_idx
                    doc_seq = f"{doc_idx:07d}"
                    document_id = f"{job.hoso_code}.{doc_seq}"
                    seg_manifest_pages = pages_sorted[seg.start_index : seg.end_index + 1]
                    seg_images = local_images[seg.start_index : seg.end_index + 1]
                    seg_ocr_pages = [
                        ocr_pages[i].model_copy(update={"doc_page_index": local_i})
                        for local_i, i in enumerate(range(seg.start_index, seg.end_index + 1), start=1)
                    ]
                    seg_paper_sizes = [p.paper_size for p in seg_manifest_pages]
                    suggested_fields, field_boxes = self.metadata_extractor.extract(seg_ocr_pages)
                    prepared_docs.append(
                        {
                            "doc_idx": doc_idx,
                            "seg": seg,
                            "doc_seq": doc_seq,
                            "document_id": document_id,
                            "seg_images": seg_images,
                            "seg_ocr_pages": seg_ocr_pages,
                            "seg_paper_sizes": seg_paper_sizes,
                            "suggested_fields": suggested_fields,
                            "field_boxes": field_boxes,
                        }
                    )
            _emit_progress("SPLIT + Metadata", processed_pages, total_pages, total_docs, total_docs, "file")

            t_split_done = time.perf_counter()
            # 4a. Build adaptive MRC / Flate PDF/A-2b documents in parallel (without spawning JVM per doc)
            self._check_cancel(job.job_id)
            _emit_progress("Compress + Compile", processed_pages, total_pages, 0, total_docs, "file")

            def _build_single_doc(prep: dict[str, Any]) -> dict[str, Any]:
                self._check_cancel(job.job_id)
                local_pdf = job_dir / f"{prep['doc_seq']}.pdf"
                build_res = self.pdfa_builder.build_mrc_pdfa(
                    image_paths=prep["seg_images"],
                    ocr_pages=prep["seg_ocr_pages"],
                    paper_sizes=prep["seg_paper_sizes"],
                    output_pdf_path=local_pdf,
                    target_max_kb=job.target_max_kb,
                )
                return {
                    **prep,
                    "local_pdf": local_pdf,
                    "build_res": build_res,
                    "pdfa_valid": True,
                    "verapdf_warnings": [],
                }

            doc_workers = min(max_workers, max(1, len(prepared_docs)))
            doc_report_step = max(1, min(5, total_docs // 10)) if total_docs >= 10 else 1
            if doc_workers > 1:
                with ThreadPoolExecutor(max_workers=doc_workers, thread_name_prefix="mod02-pdf") as pool:
                    build_futures = [pool.submit(_build_single_doc, prep) for prep in prepared_docs]
                    built_docs: list[dict[str, Any]] = []
                    built_done = 0
                    last_doc_ts = time.perf_counter()
                    try:
                        for fut in as_completed(build_futures):
                            built_docs.append(fut.result())
                            built_done += 1
                            now_ts = time.perf_counter()
                            if (
                                built_done % doc_report_step == 0
                                or built_done == total_docs
                                or (now_ts - last_doc_ts) >= 2.0
                            ):
                                _emit_progress(
                                    "Compress + Compile",
                                    processed_pages,
                                    total_pages,
                                    built_done,
                                    total_docs,
                                    "file",
                                )
                                last_doc_ts = now_ts
                    except Exception:
                        for fut in build_futures:
                            fut.cancel()
                        raise
                built_docs.sort(key=lambda item: item["doc_idx"])
            else:
                built_docs = []
                for idx_doc, prep in enumerate(prepared_docs, start=1):
                    built_docs.append(_build_single_doc(prep))
                    _emit_progress(
                        "Compress + Compile",
                        processed_pages,
                        total_pages,
                        idx_doc,
                        total_docs,
                        "file",
                    )

            t_mrc_done = time.perf_counter()
            # 4b. Batch veraPDF CLI profile 2b validation (1 JVM invocation for the whole batch!)
            self._check_cancel(job.job_id)
            _emit_progress("Check veraPDF", processed_pages, total_pages, 0, total_docs, "file")
            if not self.pdfa_validator.is_available() and not self.settings.verapdf_required:
                for item in built_docs:
                    logger.warning(
                        "veraPDF CLI unavailable and VERAPDF_REQUIRED=false (dev mode); skipping validation for %s",
                        item["document_id"],
                    )
                    item["pdfa_valid"] = False
                    item["verapdf_warnings"].append(WarningCodes.VERAPDF_SKIPPED_DEV_WARN)
            else:
                validate_batch_fn = getattr(self.pdfa_validator, "validate_batch", None)
                primary_paths = [item["local_pdf"] for item in built_docs]
                verapdf_emit_lock = threading.Lock()
                last_verapdf_ts = time.perf_counter()
                last_verapdf_done = 0
                verapdf_step = max(1, min(4, total_docs // 12)) if total_docs >= 12 else 1

                def _on_verapdf_progress(done_files: int, total_files: int) -> None:
                    nonlocal last_verapdf_ts, last_verapdf_done
                    with verapdf_emit_lock:
                        if done_files <= last_verapdf_done and done_files < total_files:
                            return
                        now_ts = time.perf_counter()
                        if (
                            done_files >= total_files
                            or (done_files - last_verapdf_done) >= verapdf_step
                            or (now_ts - last_verapdf_ts) >= 0.6
                        ):
                            last_verapdf_done = max(last_verapdf_done, done_files)
                            last_verapdf_ts = now_ts
                            _emit_progress(
                                "Check veraPDF",
                                processed_pages,
                                total_pages,
                                last_verapdf_done,
                                total_files,
                                "file",
                            )

                if callable(validate_batch_fn):
                    try:
                        primary_results = validate_batch_fn(
                            primary_paths,
                            on_progress=_on_verapdf_progress,
                        )
                    except TypeError:
                        primary_results = validate_batch_fn(primary_paths)
                else:
                    primary_results = {}
                    for idx_v, p in enumerate(primary_paths, start=1):
                        primary_results[p] = self.pdfa_validator.validate(p)
                        _on_verapdf_progress(idx_v, total_docs)

                failed_items: list[dict[str, Any]] = []
                for item in built_docs:
                    val_res = primary_results[item["local_pdf"]]
                    if not val_res.is_valid:
                        logger.warning(
                            "veraPDF primary validation failed for %s (%s); retrying 1x non-MRC ICC sRGB fallback",
                            item["document_id"],
                            val_res.summary,
                        )
                        item["build_res"] = self.pdfa_builder.build_fallback_icc_pdfa(
                            image_paths=item["seg_images"],
                            ocr_pages=item["seg_ocr_pages"],
                            paper_sizes=item["seg_paper_sizes"],
                            output_pdf_path=item["local_pdf"],
                            target_max_kb=job.target_max_kb,
                        )
                        failed_items.append(item)

                if failed_items:
                    fallback_paths = [item["local_pdf"] for item in failed_items]
                    if callable(validate_batch_fn):
                        fallback_results = validate_batch_fn(fallback_paths)
                    else:
                        fallback_results = {p: self.pdfa_validator.validate(p) for p in fallback_paths}

                    for item in failed_items:
                        val_res = fallback_results[item["local_pdf"]]
                        if not val_res.is_valid:
                            raise VeraPdfValidationError(
                                f"veraPDF profile 2b failed after fallback for {item['document_id']}: {val_res.summary}"
                            )

            _emit_progress("Check veraPDF", processed_pages, total_pages, total_docs, total_docs, "file")

            t_verapdf_done = time.perf_counter()
            # 4c. Upload validated PDF/A-2b and OCR JSON artifacts to pdfa-clean in parallel
            self._check_cancel(job.job_id)
            _emit_progress("UPLOAD", processed_pages, total_pages, 0, total_docs, "file")

            def _upload_single_doc(item: dict[str, Any]) -> tuple[int, DocumentResultSummary]:
                self._check_cancel(job.job_id)
                seg = item["seg"]
                doc_seq = item["doc_seq"]
                document_id = item["document_id"]
                seg_ocr_pages = item["seg_ocr_pages"]
                suggested_fields = item["suggested_fields"]
                field_boxes = item["field_boxes"]
                local_pdf = item["local_pdf"]
                build_res = item["build_res"]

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

                pdf_key = item.get("custom_pdf_key") or f"{job.phong_code}/{job.hoso_code}/{doc_seq}.pdf"
                ocr_json_key = item.get("custom_ocr_key") or f"{job.phong_code}/{job.hoso_code}/{doc_seq}.ocr.json"

                pdf_sha256 = self.storage.upload_file(
                    bucket=self.settings.s3_bucket_clean,
                    object_key=pdf_key,
                    local_path=local_pdf,
                    content_type="application/pdf",
                )
                if not item.get("is_overwrite_existing"):
                    with uploaded_lock:
                        uploaded_clean_keys.append(pdf_key)

                ocr_json_bytes = ocr_doc_detail.model_dump_json(indent=None).encode("utf-8")
                ocr_json_sha256 = self.storage.upload_bytes(
                    bucket=self.settings.s3_bucket_clean,
                    object_key=ocr_json_key,
                    data=ocr_json_bytes,
                    content_type="application/json; charset=utf-8",
                )
                if not item.get("is_overwrite_existing"):
                    with uploaded_lock:
                        uploaded_clean_keys.append(ocr_json_key)

                doc_warnings = list(build_res.warnings) + list(item["verapdf_warnings"])
                if seg.low_confidence_flag:
                    doc_warnings.append(WarningCodes.LOW_SPLIT_CONFIDENCE_WARN)

                return item["doc_idx"], DocumentResultSummary(
                    document_id=document_id,
                    doc_seq=doc_seq,
                    page_range=[seg.page_numbers[0], seg.page_numbers[-1]],
                    pdfa_object_key=pdf_key,
                    pdfa_sha256=pdf_sha256,
                    ocr_json_key=ocr_json_key,
                    ocr_json_sha256=ocr_json_sha256,
                    pdfa_valid=item["pdfa_valid"],
                    avg_page_size_kb=build_res.avg_page_size_kb,
                    split_confidence=seg.split_confidence,
                    low_confidence_flag=seg.low_confidence_flag,
                    warnings=doc_warnings,
                    suggested_fields=suggested_fields,
                )

            if doc_workers > 1:
                with ThreadPoolExecutor(max_workers=doc_workers, thread_name_prefix="mod02-up") as pool:
                    up_futures = [pool.submit(_upload_single_doc, item) for item in built_docs]
                    doc_results: list[tuple[int, DocumentResultSummary]] = []
                    up_done = 0
                    last_up_ts = time.perf_counter()
                    try:
                        for fut in as_completed(up_futures):
                            doc_results.append(fut.result())
                            up_done += 1
                            now_ts = time.perf_counter()
                            if (
                                up_done % doc_report_step == 0
                                or up_done == total_docs
                                or (now_ts - last_up_ts) >= 2.0
                            ):
                                _emit_progress(
                                    "UPLOAD",
                                    processed_pages,
                                    total_pages,
                                    up_done,
                                    total_docs,
                                    "file",
                                )
                                last_up_ts = now_ts
                    except Exception:
                        for fut in up_futures:
                            fut.cancel()
                        raise
                doc_results.sort(key=lambda pair: pair[0])
                doc_summaries = [pair[1] for pair in doc_results]
            else:
                doc_summaries = []
                for idx_up, item in enumerate(built_docs, start=1):
                    doc_summaries.append(_upload_single_doc(item)[1])
                    _emit_progress("UPLOAD", processed_pages, total_pages, idx_up, total_docs, "file")

            # Final CANCEL_JOB guard before committing COMPLETED (catches cancels fired during parallel uploads)
            self._check_cancel(job.job_id)

            metrics = self._compute_metrics(total_pages, processed_pages, started)
            self.control.update_throughput(metrics.pages_per_min)
            logger.info(
                "Job %s stage breakdown: OCR=%.2fs SPLIT=%.2fs MRC=%.2fs VERAPDF=%.2fs UPLOAD=%.2fs TOTAL=%.2fs (%.1f ppm)",
                job.job_id,
                t_ocr_done - started,
                t_split_done - t_ocr_done,
                t_mrc_done - t_split_done,
                t_verapdf_done - t_mrc_done,
                time.perf_counter() - t_verapdf_done,
                metrics.elapsed_ms / 1000.0,
                metrics.pages_per_min,
            )

            result = OcrJobResult(
                job_id=job.job_id,
                batch_id=job.batch_id,
                phong_code=job.phong_code,
                hoso_code=job.hoso_code,
                node_id=self.settings.node_id,
                status="COMPLETED",
                sync_mode=job.sync_mode,
                documents=doc_summaries,
                metrics=metrics,
            )
            self._deliver_optional_webhook(job.callback_url, result)
            return result

        except JobCancelledError as cancel_exc:
            logger.info("Job %s cancelled cleanly: %s", job.job_id, cancel_exc.reason)
            if uploaded_clean_keys and job.sync_mode != "REPLACE_DOC":
                self.storage.delete_objects(self.settings.s3_bucket_clean, uploaded_clean_keys)
            metrics = self._compute_metrics(total_pages, processed_pages, started)
            result = OcrJobResult(
                job_id=job.job_id,
                batch_id=job.batch_id,
                phong_code=job.phong_code,
                hoso_code=job.hoso_code,
                node_id=self.settings.node_id,
                status="CANCELLED",
                sync_mode=job.sync_mode,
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

