"""Offline ONNX Runtime multilingual OCR plugin pipeline (vi, en, fr, ru)."""

from __future__ import annotations

import logging
import re
from pathlib import Path
from typing import Protocol

import cv2
import numpy as np
from PIL import Image

from ..models import LanguageCode, OcrLine, OcrPageDetail

logger = logging.getLogger(__name__)

# Character-set heuristics for Language Router
_CYRILLIC_RE = re.compile(r"[\u0400-\u04FF]")
_VIETNAMESE_UNIQUE_RE = re.compile(
    r"[ăĂâÂđĐơƠưƯạẠảẢấẤầẦẩẨẫẪậẬắẮằẰẳẲẵẴặẶẹẸẻẺẽẼếẾềỀểỂễỄệỆỉỈịỊọỌỏỎốỐồỒổỔỗỖộỘớỚờỜởỞỡỠợỢụỤủỦứỨừỪửỬữỮựỰỳỲỵỴỷỶỹỸ]"
)
_FRENCH_ACCENT_RE = re.compile(r"[çÇœŒæÆéÉèÈêÊëËàÀâÂùÙûÛîÎïÏôÔÿŸ]")


class LanguageRouter:
    """Routes detected text lines/crops to vi, en, fr, or ru recognition models."""

    def route_text(self, text: str, allowed_languages: list[LanguageCode]) -> LanguageCode:
        allowed = list(allowed_languages) if allowed_languages else ["vi", "en"]
        if "ru" in allowed and _CYRILLIC_RE.search(text):
            return "ru"
        if "vi" in allowed and _VIETNAMESE_UNIQUE_RE.search(text):
            return "vi"
        if "fr" in allowed and _FRENCH_ACCENT_RE.search(text):
            # Distinguish French accents from Vietnamese overlapping accents (é/è/ê/à/â/ô/ù)
            if "vi" not in allowed or re.search(r"[çÇœŒæÆëËïÏûÛÿŸ]", text) or re.search(
                r"\b(le|la|les|des|une|pour|avec|dans|est|sont|république|arrêté|décret)\b",
                text,
                re.IGNORECASE,
            ):
                return "fr"
        if "en" in allowed and text.isascii() and re.search(r"[A-Za-z]", text):
            if "vi" not in allowed or re.search(
                r"\b(the|and|for|with|from|date|subject|decision|report|contract|page)\b",
                text,
                re.IGNORECASE,
            ):
                return "en"
        return allowed[0]

    def select_recognizer_family(self, languages: list[LanguageCode]) -> list[str]:
        """Determine ordered ONNX recognizer keys needed for a job's language list."""
        families: list[str] = []
        if "vi" in languages:
            families.append("viesvtr_v7")
        if any(lang in languages for lang in ("en", "fr")):
            families.append("ppocr_latin")
        if "ru" in languages:
            families.append("ppocr_cyrillic")
        return families or ["viesvtr_v7"]


class TextDetectorPlugin(Protocol):
    """Interface for text-line detection plugins (e.g. PP-OCRv6 Medium Det ONNX)."""

    name: str

    def detect_lines(self, image_rgb: np.ndarray) -> list[tuple[int, int, int, int]]: ...


class TextRecognizerPlugin(Protocol):
    """Interface for text-line recognition plugins (VieSVTR v7 / PP-OCR ONNX)."""

    name: str

    def recognize_line(
        self,
        crop_rgb: np.ndarray,
        preferred_lang: LanguageCode,
    ) -> tuple[str, float]: ...


class OnnxPaddleTextDetector:
    """PP-OCRv6 Medium Det ONNX text detector with classical OpenCV morphological line fallback."""

    name = "ppocrv6_medium_det_onnx"

    def __init__(self, model_path: Path | None = None) -> None:
        self.model_path = model_path
        self._session = None
        if model_path is not None and model_path.exists():
            try:
                import onnxruntime as ort

                self._session = ort.InferenceSession(
                    str(model_path),
                    providers=["CPUExecutionProvider"],
                )
                logger.info("Loaded ONNX text detector: %s", model_path)
            except Exception as exc:
                logger.warning("Failed loading ONNX detector %s (%s); using OpenCV fallback", model_path, exc)

    @property
    def is_onnx_loaded(self) -> bool:
        return self._session is not None

    def detect_lines(self, image_rgb: np.ndarray) -> list[tuple[int, int, int, int]]:
        h, w = image_rgb.shape[:2]
        if self._session is not None:
            try:
                return self._detect_onnx(image_rgb)
            except Exception as exc:
                logger.warning("ONNX detector runtime fallback to OpenCV: %s", exc)
        return self._detect_opencv_lines(image_rgb, w, h)

    def _detect_onnx(self, image_rgb: np.ndarray) -> list[tuple[int, int, int, int]]:
        h, w = image_rgb.shape[:2]
        target_h = max(32, (min(h, 960) // 32) * 32)
        target_w = max(32, (min(w, 960) // 32) * 32)
        resized = cv2.resize(image_rgb, (target_w, target_h)).astype(np.float32) / 255.0
        mean = np.array([0.485, 0.456, 0.406], dtype=np.float32)
        std = np.array([0.229, 0.224, 0.225], dtype=np.float32)
        norm = ((resized - mean) / std).transpose(2, 0, 1)[None, ...]

        inp_name = self._session.get_inputs()[0].name
        prob_map = self._session.run(None, {inp_name: norm})[0][0, 0]
        binary = (prob_map > 0.3).astype(np.uint8) * 255
        contours, _ = cv2.findContours(binary, cv2.RETR_EXTERNAL, cv2.CHAIN_APPROX_SIMPLE)
        scale_x = w / float(prob_map.shape[1])
        scale_y = h / float(prob_map.shape[0])
        boxes: list[tuple[int, int, int, int]] = []
        for cnt in contours:
            x, y, bw, bh = cv2.boundingRect(cnt)
            if bw < 6 or bh < 4:
                continue
            boxes.append(
                (
                    max(0, int(x * scale_x)),
                    max(0, int(y * scale_y)),
                    min(w, int((x + bw) * scale_x)),
                    min(h, int((y + bh) * scale_y)),
                )
            )
        boxes.sort(key=lambda b: (b[1], b[0]))
        return boxes

    @staticmethod
    def _detect_opencv_lines(image_rgb: np.ndarray, w: int, h: int) -> list[tuple[int, int, int, int]]:
        gray = cv2.cvtColor(image_rgb, cv2.COLOR_RGB2GRAY)
        inv = cv2.adaptiveThreshold(
            gray,
            255,
            cv2.ADAPTIVE_THRESH_GAUSSIAN_C,
            cv2.THRESH_BINARY_INV,
            25,
            15,
        )
        kernel_w = max(15, w // 45)
        kernel = cv2.getStructuringElement(cv2.MORPH_RECT, (kernel_w, 3))
        dilated = cv2.dilate(inv, kernel, iterations=1)
        contours, _ = cv2.findContours(dilated, cv2.RETR_EXTERNAL, cv2.CHAIN_APPROX_SIMPLE)
        boxes: list[tuple[int, int, int, int]] = []
        for cnt in contours:
            x, y, bw, bh = cv2.boundingRect(cnt)
            if bw < 16 or bh < 8 or bh > int(h * 0.25):
                continue
            boxes.append((x, y, min(w, x + bw), min(h, y + bh)))
        boxes.sort(key=lambda b: (b[1], b[0]))
        return boxes


class OnnxMultiScriptRecognizer:
    """Offline ONNX recognizer routing VieSVTR v7 (vi), PP-OCR Latin (en/fr), PP-OCR Cyrillic (ru)."""

    name = "onnx_multiscript_rec"

    def __init__(self, models_dir: Path) -> None:
        self.models_dir = models_dir
        self._sessions: dict[str, object] = {}
        self._charsets: dict[str, list[str]] = {}
        self._load_available_models()

    def _load_available_models(self) -> None:
        candidates = {
            "viesvtr_v7": ("viesvtr_v7_rec.onnx", "viesvtr_v7_dict.txt"),
            "ppocr_latin": ("ppocr_latin_rec.onnx", "ppocr_latin_dict.txt"),
            "ppocr_cyrillic": ("ppocr_cyrillic_rec.onnx", "ppocr_cyrillic_dict.txt"),
        }
        for key, (onnx_name, dict_name) in candidates.items():
            model_path = self.models_dir / onnx_name
            if not model_path.exists():
                continue
            try:
                import onnxruntime as ort

                self._sessions[key] = ort.InferenceSession(
                    str(model_path),
                    providers=["CPUExecutionProvider"],
                )
                dict_path = self.models_dir / dict_name
                if dict_path.exists():
                    chars = [line.rstrip("\r\n") for line in dict_path.read_text(encoding="utf-8").splitlines()]
                    self._charsets[key] = [""] + chars
                logger.info("Loaded ONNX recognizer plugin %s from %s", key, model_path)
            except Exception as exc:
                logger.warning("Failed loading recognizer %s: %s", model_path, exc)

    @property
    def loaded_models(self) -> list[str]:
        return sorted(self._sessions.keys())

    def recognize_line(
        self,
        crop_rgb: np.ndarray,
        preferred_lang: LanguageCode,
    ) -> tuple[str, float]:
        family = (
            "ppocr_cyrillic"
            if preferred_lang == "ru"
            else "viesvtr_v7"
            if preferred_lang == "vi"
            else "ppocr_latin"
        )
        session = self._sessions.get(family) or next(iter(self._sessions.values()), None)
        if session is None:
            # No ONNX weights mounted in dev/CI sandbox — return empty text cleanly
            return "", 0.0
        return self._run_ctc_session(
            session,
            self._charsets.get(family, []),
            crop_rgb,
            target_h=64 if family == "viesvtr_v7" else 48,
            max_w=1600 if family == "viesvtr_v7" else 640,
            w_stride=4 if family == "viesvtr_v7" else 1,
        )

    @staticmethod
    def _run_ctc_session(
        session: object,
        charset: list[str],
        crop_rgb: np.ndarray,
        target_h: int = 48,
        max_w: int = 640,
        w_stride: int = 1,
    ) -> tuple[str, float]:
        h, w = crop_rgb.shape[:2]
        raw_w = int(np.ceil(target_h * (w / float(max(1, h)))))
        if w_stride > 1:
            raw_w = int(np.ceil(raw_w / float(w_stride)) * w_stride)
        target_w = max(32, min(max_w, raw_w))
        interp = cv2.INTER_AREA if h > target_h else cv2.INTER_LINEAR
        resized = cv2.resize(crop_rgb, (target_w, target_h), interpolation=interp).astype(np.float32) / 255.0
        norm = ((resized - 0.5) / 0.5).transpose(2, 0, 1)[None, ...]
        inp_name = session.get_inputs()[0].name  # type: ignore[attr-defined]
        logits = session.run(None, {inp_name: norm})[0][0]  # type: ignore[attr-defined]

        shifted = logits - np.max(logits, axis=-1, keepdims=True)
        exp = np.exp(shifted)
        probs_mat = exp / np.sum(exp, axis=-1, keepdims=True)
        indices = np.argmax(probs_mat, axis=-1)
        probs = np.max(probs_mat, axis=-1)
        chars: list[str] = []
        confs: list[float] = []
        prev = -1
        for idx, prob in zip(indices, probs):
            i = int(idx)
            if i != prev and i > 0 and i < len(charset):
                chars.append(charset[i])
                confs.append(float(min(1.0, max(0.0, prob))))
            prev = i
        avg_conf = sum(confs) / len(confs) if confs else 0.0
        return "".join(chars).strip(), round(avg_conf, 4)


class MultilingualOcrPipeline:
    """Orchestrates Text Detection -> Language Router -> Recognition for a page."""

    def __init__(
        self,
        models_dir: Path,
        detector: TextDetectorPlugin | None = None,
        recognizer: TextRecognizerPlugin | None = None,
        router: LanguageRouter | None = None,
    ) -> None:
        self.models_dir = models_dir
        default_det_path = models_dir / "ppocrv6_medium_det.onnx"
        if not default_det_path.exists() and (models_dir / "ppocr_det.onnx").exists():
            default_det_path = models_dir / "ppocr_det.onnx"
        self.detector = detector or OnnxPaddleTextDetector(default_det_path)
        self.recognizer = recognizer or OnnxMultiScriptRecognizer(models_dir)
        self.router = router or LanguageRouter()

    @property
    def loaded_models(self) -> list[str]:
        loaded: list[str] = []
        if isinstance(self.detector, OnnxPaddleTextDetector) and self.detector.is_onnx_loaded:
            loaded.append(self.detector.name)
        if isinstance(self.recognizer, OnnxMultiScriptRecognizer):
            loaded.extend(self.recognizer.loaded_models)
        return loaded

    def process_page(
        self,
        image_path: Path,
        page_no: int,
        doc_page_index: int,
        dpi: int,
        languages: list[LanguageCode],
    ) -> OcrPageDetail:
        with Image.open(image_path) as img:
            rgb_img = img.convert("RGB")
            width_px, height_px = rgb_img.size
            arr = np.asarray(rgb_img)

        boxes = self.detector.detect_lines(arr)
        ocr_lines: list[OcrLine] = []
        lang_counts: dict[str, int] = {}

        primary_lang: LanguageCode = languages[0] if languages else "vi"
        for x1, y1, x2, y2 in boxes:
            crop = arr[y1:y2, x1:x2]
            if crop.size == 0:
                continue
            text, conf = self.recognizer.recognize_line(crop, primary_lang)
            if not text:
                continue
            routed_lang = self.router.route_text(text, languages)
            # Re-recognize if router detected a different script family (e.g. Cyrillic vs Latin)
            if routed_lang != primary_lang and routed_lang in languages:
                alt_text, alt_conf = self.recognizer.recognize_line(crop, routed_lang)
                if alt_text and alt_conf >= conf:
                    text, conf = alt_text, alt_conf

            bbox_norm = [
                round(max(0.0, min(1.0, x1 / float(width_px))), 6),
                round(max(0.0, min(1.0, y1 / float(height_px))), 6),
                round(max(0.0, min(1.0, x2 / float(width_px))), 6),
                round(max(0.0, min(1.0, y2 / float(height_px))), 6),
            ]
            ocr_lines.append(
                OcrLine(
                    text=text,
                    bbox_norm=bbox_norm,
                    confidence=round(max(0.0, min(1.0, conf)), 4),
                    language=routed_lang,
                )
            )
            lang_counts[routed_lang] = lang_counts.get(routed_lang, 0) + 1

        dominant_lang = (
            max(lang_counts.items(), key=lambda kv: kv[1])[0]
            if lang_counts
            else primary_lang
        )
        return OcrPageDetail(
            page_no=page_no,
            doc_page_index=doc_page_index,
            width_px=width_px,
            height_px=height_px,
            dpi=dpi,
            language=dominant_lang,
            lines=ocr_lines,
        )

