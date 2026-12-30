"""Offline veraPDF CLI wrapper (profile 2b) with XML/MRR report parsing."""

from __future__ import annotations

import logging
import shutil
import subprocess
import xml.etree.ElementTree as ET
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
        if not self.is_available():
            return VeraPdfResult(
                is_valid=False,
                profile=self.profile,
                failed_rules=["VERAPDF_CLI_NOT_FOUND"],
                summary=f"veraPDF CLI executable not found: {self.cli_path}",
            )

        cmd = [self.cli_path, "--flavour", self.profile, "--format", "mrr", str(pdf_path)]
        try:
            proc = subprocess.run(
                cmd,
                capture_output=True,
                text=True,
                timeout=self.timeout_sec,
                check=False,
            )
        except subprocess.TimeoutExpired:
            return VeraPdfResult(
                is_valid=False,
                profile=self.profile,
                failed_rules=["VERAPDF_TIMEOUT"],
                summary=f"veraPDF CLI timed out after {self.timeout_sec}s",
            )
        except OSError as exc:
            return VeraPdfResult(
                is_valid=False,
                profile=self.profile,
                failed_rules=["VERAPDF_EXEC_ERROR"],
                summary=str(exc),
            )

        return parse_verapdf_mrr_xml(proc.stdout, self.profile, stderr=proc.stderr, returncode=proc.returncode)


def parse_verapdf_mrr_xml(
    xml_text: str,
    profile: str = "2b",
    stderr: str = "",
    returncode: int = 0,
) -> VeraPdfResult:
    """Parse veraPDF Machine Readable Report (MRR) XML output."""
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

