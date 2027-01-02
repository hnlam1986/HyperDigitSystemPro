"""Offline veraPDF CLI wrapper (profile 2b) with XML/MRR report parsing."""

from __future__ import annotations

import logging
import math
import shutil
import subprocess
import threading
import xml.etree.ElementTree as ET
from collections.abc import Callable
from concurrent.futures import ThreadPoolExecutor, as_completed
from dataclasses import dataclass, field
from pathlib import Path
from typing import Protocol

logger = logging.getLogger(__name__)


@dataclass
class VeraPdfResult:
    is_valid: bool
    profile: str
    failed_rules: list[str] = field(default_factory=list)
    summary: str = ""


class PdfaValidator(Protocol):
    def is_available(self) -> bool: ...

    def validate(self, pdf_path: Path) -> VeraPdfResult: ...


class VeraPdfCliValidator:
    """Invokes offline veraPDF CLI (`verapdf --flavour 2b --format mrr`) to verify PDF/A-2b."""

    def __init__(
        self,
        cli_path: str = "verapdf",
        profile: str = "2b",
        timeout_sec: int = 60,
    ) -> None:
        self.cli_path = cli_path
        self.profile = profile
        self.timeout_sec = timeout_sec

    def is_available(self) -> bool:
        return shutil.which(self.cli_path) is not None

    def validate(self, pdf_path: Path) -> VeraPdfResult:
        return self.validate_batch([pdf_path])[pdf_path]

    def validate_batch(
        self,
        pdf_paths: list[Path],
        chunk_size: int = 100,
        max_parallel_jvms: int = 4,
        on_progress: Callable[[int, int], None] | None = None,
    ) -> dict[Path, VeraPdfResult]:
        """Validate multiple PDF/A files in parallel JVM batches with live per-file MRR XML progress streaming."""
        if not pdf_paths:
            return {}

        total_files = len(pdf_paths)
        if not self.is_available():
            missing = VeraPdfResult(
                is_valid=False,
                profile=self.profile,
                failed_rules=["VERAPDF_CLI_NOT_FOUND"],
                summary=f"veraPDF CLI executable not found: {self.cli_path}",
            )
            return {p: missing for p in pdf_paths}

        # Split batches across up to 4 concurrent JVMs; cap per-chunk size on large batches so progress ticks smoothly
        if total_files >= 16 and max_parallel_jvms > 1:
            workers = min(max_parallel_jvms, max(2, total_files // 10))
            max_step = min(max(1, chunk_size), 16) if total_files > 48 else max(1, chunk_size)
            step = min(max_step, int(math.ceil(total_files / float(workers))))
        else:
            workers = 1
            step = max(1, chunk_size)

        chunks = [pdf_paths[i : i + step] for i in range(0, total_files, step)]
        progress_lock = threading.Lock()
        completed_count = 0

        def _advance_progress(delta: int) -> None:
            nonlocal completed_count
            if delta <= 0 or on_progress is None:
                return
            with progress_lock:
                completed_count = min(total_files, completed_count + delta)
                current = completed_count
            try:
                on_progress(current, total_files)
            except Exception:
                pass

        def _run_chunk(chunk: list[Path]) -> dict[Path, VeraPdfResult]:
            cmd = [
                self.cli_path,
                "--flavour",
                self.profile,
                "--format",
                "mrr",
                *[str(p) for p in chunk],
            ]
            chunk_timeout = max(self.timeout_sec, self.timeout_sec + len(chunk) * 2)
            chunk_reported = 0
            try:
                proc = subprocess.Popen(
                    cmd,
                    stdout=subprocess.PIPE,
                    stderr=subprocess.PIPE,
                    text=True,
                    encoding="utf-8",
                    errors="replace",
                    bufsize=1,
                )
            except OSError as exc:
                _advance_progress(len(chunk))
                err = VeraPdfResult(
                    is_valid=False,
                    profile=self.profile,
                    failed_rules=["VERAPDF_EXEC_ERROR"],
                    summary=str(exc),
                )
                return {p: err for p in chunk}

            stderr_chunks: list[str] = []

            def _drain_stderr() -> None:
                assert proc.stderr is not None
                try:
                    stderr_chunks.append(proc.stderr.read())
                except Exception:
                    pass

            stderr_thread = threading.Thread(target=_drain_stderr, daemon=True)
            stderr_thread.start()

            timed_out = threading.Event()

            def _on_timeout() -> None:
                timed_out.set()
                try:
                    proc.kill()
                except OSError:
                    pass

            timer = threading.Timer(chunk_timeout, _on_timeout)
            timer.daemon = True
            timer.start()

            stdout_chunks: list[str] = []
            try:
                assert proc.stdout is not None
                for line in proc.stdout:
                    stdout_chunks.append(line)
                    if "</job>" in line:
                        jobs_in_line = line.count("</job>")
                        remaining = len(chunk) - chunk_reported
                        delta = min(jobs_in_line, remaining)
                        if delta > 0:
                            chunk_reported += delta
                            _advance_progress(delta)
                proc.wait()
            finally:
                timer.cancel()
                stderr_thread.join(timeout=2.0)

            if chunk_reported < len(chunk):
                _advance_progress(len(chunk) - chunk_reported)

            if timed_out.is_set():
                err = VeraPdfResult(
                    is_valid=False,
                    profile=self.profile,
                    failed_rules=["VERAPDF_TIMEOUT"],
                    summary=f"veraPDF CLI batch timed out after {chunk_timeout}s ({len(chunk)} files)",
                )
                return {p: err for p in chunk}

            return parse_verapdf_batch_mrr_xml(
                "".join(stdout_chunks),
                chunk,
                self.profile,
                stderr="".join(stderr_chunks),
                returncode=proc.returncode or 0,
            )

        results: dict[Path, VeraPdfResult] = {}
        if workers > 1 and len(chunks) > 1:
            with ThreadPoolExecutor(max_workers=workers, thread_name_prefix="mod02-verapdf") as pool:
                futures = [pool.submit(_run_chunk, chunk) for chunk in chunks]
                for fut in as_completed(futures):
                    results.update(fut.result())
        else:
            for chunk in chunks:
                results.update(_run_chunk(chunk))

        return results


def _parse_validation_report_element(val_report: ET.Element | None, profile: str) -> VeraPdfResult:
    if val_report is None:
        return VeraPdfResult(
            is_valid=False,
            profile=profile,
            failed_rules=["VERAPDF_NO_VALIDATION_REPORT"],
            summary="No validationReport node found in veraPDF MRR output",
        )

    is_compliant = val_report.attrib.get("isCompliant", "false").lower() == "true"
    failed_rules: list[str] = []
    for elem in val_report.iter():
        if elem.tag.endswith("rule") and elem.attrib.get("status", "").lower() == "failed":
            spec = elem.attrib.get("specification", "")
            clause = elem.attrib.get("clause", "")
            test_no = elem.attrib.get("testNumber", "")
            failed_rules.append(f"{spec}:{clause}#{test_no}".strip(":#"))

    summary = (
        f"PDF/A-{profile} compliant"
        if is_compliant
        else f"PDF/A-{profile} validation failed ({len(failed_rules)} rule(s): {', '.join(failed_rules[:5])})"
    )
    return VeraPdfResult(
        is_valid=is_compliant,
        profile=profile,
        failed_rules=failed_rules,
        summary=summary,
    )


def parse_verapdf_mrr_xml(
    xml_text: str,
    profile: str = "2b",
    stderr: str = "",
    returncode: int = 0,
) -> VeraPdfResult:
    """Parse single-file veraPDF Machine Readable Report (MRR) XML output."""
    if not xml_text.strip():
        return VeraPdfResult(
            is_valid=False,
            profile=profile,
            failed_rules=["VERAPDF_EMPTY_OUTPUT"],
            summary=f"Empty veraPDF output (rc={returncode}): {stderr.strip()}",
        )
    try:
        root = ET.fromstring(xml_text)
    except ET.ParseError as exc:
        return VeraPdfResult(
            is_valid=False,
            profile=profile,
            failed_rules=["VERAPDF_XML_PARSE_ERROR"],
            summary=f"Malformed veraPDF XML: {exc}",
        )

    val_report = None
    for elem in root.iter():
        if elem.tag.endswith("validationReport"):
            val_report = elem
            break
    return _parse_validation_report_element(val_report, profile)


def parse_verapdf_batch_mrr_xml(
    xml_text: str,
    pdf_paths: list[Path],
    profile: str = "2b",
    stderr: str = "",
    returncode: int = 0,
) -> dict[Path, VeraPdfResult]:
    """Parse multi-file veraPDF MRR XML output (<jobs><job>...) back to each input PDF Path."""
    if not xml_text.strip():
        err = VeraPdfResult(
            is_valid=False,
            profile=profile,
            failed_rules=["VERAPDF_EMPTY_OUTPUT"],
            summary=f"Empty veraPDF output (rc={returncode}): {stderr.strip()}",
        )
        return {p: err for p in pdf_paths}

    try:
        root = ET.fromstring(xml_text)
    except ET.ParseError as exc:
        err = VeraPdfResult(
            is_valid=False,
            profile=profile,
            failed_rules=["VERAPDF_XML_PARSE_ERROR"],
            summary=f"Malformed veraPDF XML: {exc}",
        )
        return {p: err for p in pdf_paths}

    by_resolved: dict[str, Path] = {}
    by_name: dict[str, Path] = {}
    for p in pdf_paths:
        try:
            by_resolved[str(p.resolve()).lower()] = p
        except OSError:
            by_resolved[str(p).lower()] = p
        by_name[p.name.lower()] = p

    job_elems = [el for el in root.iter() if el.tag.endswith("job")]
    if not job_elems and len(pdf_paths) == 1:
        val_report = next((el for el in root.iter() if el.tag.endswith("validationReport")), None)
        return {pdf_paths[0]: _parse_validation_report_element(val_report, profile)}

    results: dict[Path, VeraPdfResult] = {}
    for idx, job_el in enumerate(job_elems):
        item_name_el = next((el for el in job_el.iter() if el.tag.endswith("name")), None)
        val_report = next((el for el in job_el.iter() if el.tag.endswith("validationReport")), None)
        res = _parse_validation_report_element(val_report, profile)

        matched_path: Path | None = None
        if item_name_el is not None and item_name_el.text:
            raw_name = item_name_el.text.strip()
            try:
                norm_key = str(Path(raw_name).resolve()).lower()
            except OSError:
                norm_key = raw_name.lower()
            matched_path = by_resolved.get(norm_key) or by_name.get(Path(raw_name).name.lower())

        if matched_path is None and idx < len(pdf_paths):
            matched_path = pdf_paths[idx]
        if matched_path is not None:
            results[matched_path] = res

    for p in pdf_paths:
        if p not in results:
            results[p] = VeraPdfResult(
                is_valid=False,
                profile=profile,
                failed_rules=["VERAPDF_MISSING_JOB_RESULT"],
                summary=f"veraPDF batch report missing result for {p.name}",
            )
    return results

