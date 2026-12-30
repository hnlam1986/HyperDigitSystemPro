"""Tests for Multilingual Language Router (vi, en, fr, ru) and OCR pipeline plugin flow."""

from __future__ import annotations

from pathlib import Path

import numpy as np
from PIL import Image, ImageDraw

from mod02_worker.models import LanguageCode
from mod02_worker.pipeline.ocr_engine import LanguageRouter, MultilingualOcrPipeline


def test_language_router_detects_vi_en_fr_ru() -> None:
    router = LanguageRouter()
    langs: list[LanguageCode] = ["vi", "en", "fr", "ru"]

    assert router.route_text("Cộng hòa xã hội chủ nghĩa Việt Nam", langs) == "vi"
    assert router.route_text("Документ архивного хранения № 45", langs) == "ru"
    assert router.route_text("République française — Arrêté préfectoral", langs) == "fr"
    assert router.route_text("Decision on the archive digitization report", langs) == "en"
    assert router.select_recognizer_family(langs) == ["viesvtr_v7", "ppocr_latin", "ppocr_cyrillic"]


def test_multilingual_ocr_pipeline_normalizes_bboxes(tmp_path: Path) -> None:
    img_path = tmp_path / "sample.png"
    img = Image.new("RGB", (800, 1000), color=(255, 255, 255))
    draw = ImageDraw.Draw(img)
    draw.rectangle([80, 100, 600, 140], fill=(20, 20, 20))
    draw.rectangle([80, 200, 500, 240], fill=(20, 20, 20))
    img.save(img_path)

    class StubDetector:
        name = "stub_det"

        def detect_lines(self, image_rgb: np.ndarray) -> list[tuple[int, int, int, int]]:
            return [(80, 100, 600, 140), (80, 200, 500, 240)]

    class StubRecognizer:
        name = "stub_rec"

        def __init__(self) -> None:
            self.calls = 0

        def recognize_line(self, crop_rgb: np.ndarray, preferred_lang: LanguageCode) -> tuple[str, float]:
            self.calls += 1
            if self.calls == 1:
                return "QUYẾT ĐỊNH Số: 01/QĐ-SNV", 0.98
            return "Документ архива", 0.96

    pipeline = MultilingualOcrPipeline(
        models_dir=tmp_path,
        detector=StubDetector(),
        recognizer=StubRecognizer(),
    )
    page = pipeline.process_page(
        image_path=img_path,
        page_no=1,
        doc_page_index=1,
        dpi=300,
        languages=["vi", "ru"],
    )

    assert page.width_px == 800
    assert page.height_px == 1000
    assert len(page.lines) == 2
    assert page.lines[0].language == "vi"
    assert page.lines[0].bbox_norm == [0.1, 0.1, 0.75, 0.14]
    assert page.lines[1].language == "ru"

