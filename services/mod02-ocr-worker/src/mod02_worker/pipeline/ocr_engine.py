"""Offline ONNX Runtime multilingual OCR plugin pipeline (vi, en, fr, ru).

Aligned with HyperScanningPro's production PaddleOcrOnnxEngine:
  - Text Detection: PP-OCRv6 Medium Det (DBNet v6, aspect-preserving resize <= 1600,
    BGR ImageNet normalization, thresh=0.25, 2x2 dilation, box_thresh=0.45,
    unclip_ratio=1.6, 8% vertical padding for Vietnamese diacritics, reading-order sort).
  - Text Recognition: VieSVTR v7 (vi, height=64, stride=4, max_w=1600, CTC softmax),
    PP-OCR Latin (en/fr), PP-OCR Cyrillic (ru).
"""

from __future__ import annotations

import logging
import math
import os
import re
import subprocess
import threading
import time
from contextlib import contextmanager
from pathlib import Path
from typing import Iterator, Protocol

import cv2
import numpy as np
import psutil
from PIL import Image

from ..models import LanguageCode, OcrLine, OcrPageDetail

logger = logging.getLogger(__name__)

# Character-set heuristics for Language Router
_CYRILLIC_RE = re.compile(r"[\u0400-\u04FF]")
_VIETNAMESE_UNIQUE_RE = re.compile(
    r"[ăĂâÂđĐơƠưƯạẠảẢấẤầẦẩẨẫẪậẬắẮằẰẳẲẵẴặẶẹẸẻẺẽẼếẾềỀểỂễỄệỆỉỈịỊọỌỏỎốỐồỒổỔỗỖộỘớỚờỜởỞỡỠợỢụỤủỦứỨừỪửỬữỮựỰỳỲỵỴỷỶỹỸ]"
)
_FRENCH_ACCENT_RE = re.compile(r"[çÇœŒæÆéÉèÈêÊëËàÀâÂùÙûÛîÎïÏôÔÿŸ]")

# PP-OCRv6 DBNet normalization (BGR channel order per PP-OCRv6_det_medium/inference.yml)
_DET_MEAN_BGR = np.array([0.485, 0.456, 0.406], dtype=np.float32)
_DET_STD_BGR = np.array([0.229, 0.224, 0.225], dtype=np.float32)


class _ResizableGate:
    """Thread-safe resizable concurrency gate supporting zero-restart hot-reload."""

    def __init__(self, limit: int) -> None:
        self._cond = threading.Condition()
        self._limit = max(0, limit)
        self._in_use = 0

    def set_limit(self, new_limit: int) -> None:
        with self._cond:
            self._limit = max(0, new_limit)
            self._cond.notify_all()

    def acquire(self, blocking: bool = True, timeout: float | None = None) -> bool:
        with self._cond:
            if not blocking:
                if self._in_use < self._limit:
                    self._in_use += 1
                    return True
                return False
            deadline = (time.monotonic() + timeout) if timeout is not None else None
            while self._limit > 0 and self._in_use >= self._limit:
                if deadline is not None:
                    rem = deadline - time.monotonic()
                    if rem <= 0:
                        return False
                    self._cond.wait(timeout=min(0.5, rem))
                else:
                    self._cond.wait(timeout=0.5)
            if self._limit <= 0:
                return False
            self._in_use += 1
            return True

    def release(self) -> None:
        with self._cond:
            self._in_use = max(0, self._in_use - 1)
            self._cond.notify_all()


_GPU_MAX_CONCURRENT = max(0, int(os.getenv("ORT_GPU_MAX_CONCURRENT", "2")))
_HYBRID_CPU_SLOTS = max(0, int(os.getenv("ORT_HYBRID_CPU_SLOTS", "2")))
_GPU_MAX_TEMP_C = int(os.getenv("ORT_GPU_MAX_TEMP_C", "78"))
_GPU_RESUME_TEMP_C = max(50, _GPU_MAX_TEMP_C - 4)
_GPU_COOLDOWN_SEC = max(0.05, int(os.getenv("ORT_GPU_COOLDOWN_MS", "250")) / 1000.0)
_CPU_OCR_MAX_PERCENT = float(os.getenv("ORT_CPU_OCR_MAX_PERCENT", "80"))
_REC_BATCH_SIZE = max(1, min(32, int(os.getenv("ORT_REC_BATCH_SIZE", "16"))))
_DET_LIMIT_SIDE_LEN = max(640, min(2048, int(os.getenv("ORT_DET_LIMIT_SIDE_LEN", "1280"))))
_CPU_HELPER_INTRA_THREADS = max(2, min(6, int(os.getenv("ORT_CPU_HELPER_THREADS", "4"))))
_ORT_GPU_FP16 = os.getenv("ORT_GPU_FP16", "true").strip().lower() in ("1", "true", "yes")
_FP16_CACHE_VERSION = "v1"
_FP16_EXTRA_OP_BLOCK_LIST = {
    "Softmax",
    "LogSoftmax",
    "LayerNormalization",
    "SimplifiedLayerNormalization",
    "InstanceNormalization",
    "GroupNormalization",
    "LpNormalization",
    "ReduceMean",
    "ReduceSum",
    "ReduceSumSquare",
    "ReduceL2",
    "Pow",
    "Sqrt",
    "Exp",
}

_GPU_INFER_SEMAPHORE = _ResizableGate(max(1, _GPU_MAX_CONCURRENT))
_CPU_HYBRID_SEMAPHORE = _ResizableGate(_HYBRID_CPU_SLOTS)


def apply_runtime_tuning(
    *,
    gpu_max_concurrent: int | None = None,
    hybrid_cpu_slots: int | None = None,
    gpu_max_temp_c: int | None = None,
    cpu_ocr_max_percent: int | None = None,
    rec_batch_size: int | None = None,
) -> None:
    """Hot-reload GPU/CPU hybrid concurrency, thermal limits, and recognition batch size live."""
    global _GPU_MAX_CONCURRENT, _HYBRID_CPU_SLOTS, _GPU_MAX_TEMP_C, _GPU_RESUME_TEMP_C
    global _CPU_OCR_MAX_PERCENT, _REC_BATCH_SIZE

    if gpu_max_concurrent is not None:
        _GPU_MAX_CONCURRENT = max(0, min(4, int(gpu_max_concurrent)))
        _GPU_INFER_SEMAPHORE.set_limit(_GPU_MAX_CONCURRENT)
    if hybrid_cpu_slots is not None:
        _HYBRID_CPU_SLOTS = max(0, min(2, int(hybrid_cpu_slots)))
        _CPU_HYBRID_SEMAPHORE.set_limit(_HYBRID_CPU_SLOTS)
    if gpu_max_temp_c is not None:
        _GPU_MAX_TEMP_C = max(60, min(78, int(gpu_max_temp_c)))
        _GPU_RESUME_TEMP_C = max(50, _GPU_MAX_TEMP_C - 4)
    if cpu_ocr_max_percent is not None:
        _CPU_OCR_MAX_PERCENT = float(max(30, min(80, int(cpu_ocr_max_percent))))
    if rec_batch_size is not None:
        _REC_BATCH_SIZE = max(1, min(16, int(rec_batch_size)))

    logger.info(
        "Applied OCR runtime tuning: gpu_max_concurrent=%d hybrid_cpu_slots=%d gpu_max_temp=%dC cpu_max=%.0f%% rec_batch=%d",
        _GPU_MAX_CONCURRENT,
        _HYBRID_CPU_SLOTS,
        _GPU_MAX_TEMP_C,
        _CPU_OCR_MAX_PERCENT,
        _REC_BATCH_SIZE,
    )


class _HardwareSafetyMonitor:
    """Cached, low-overhead GPU thermal & CPU load monitor to protect 24/7 hardware."""

    def __init__(self) -> None:
        self._lock = threading.Lock()
        self._last_gpu_check = 0.0
        self._gpu_temp_c: int | None = None
        self._gpu_throttled = False
        self._last_cpu_check = 0.0
        self._cpu_percent = 0.0

    def is_gpu_overheated(self) -> bool:
        now = time.monotonic()
        with self._lock:
            if (now - self._last_gpu_check) >= 5.0:
                self._last_gpu_check = now
                temp = self._read_gpu_temp_c()
                self._gpu_temp_c = temp
                if temp is not None:
                    if not self._gpu_throttled and temp >= _GPU_MAX_TEMP_C:
                        self._gpu_throttled = True
                        logger.warning(
                            "GPU thermal guard engaged: temp=%dC >= %dC; offloading to CPU / throttling",
                            temp,
                            _GPU_MAX_TEMP_C,
                        )
                    elif self._gpu_throttled and temp <= _GPU_RESUME_TEMP_C:
                        self._gpu_throttled = False
                        logger.info(
                            "GPU thermal guard cleared: temp=%dC <= %dC; resuming full GPU speed",
                            temp,
                            _GPU_RESUME_TEMP_C,
                        )
            return self._gpu_throttled

    def is_cpu_headroom_available(self) -> bool:
        now = time.monotonic()
        with self._lock:
            if (now - self._last_cpu_check) >= 2.0:
                self._last_cpu_check = now
                try:
                    self._cpu_percent = float(psutil.cpu_percent(interval=None))
                except Exception:
                    self._cpu_percent = 0.0
            return self._cpu_percent < _CPU_OCR_MAX_PERCENT

    @staticmethod
    def _read_gpu_temp_c() -> int | None:
        try:
            proc = subprocess.run(
                ["nvidia-smi", "--query-gpu=temperature.gpu", "--format=csv,noheader,nounits"],
                capture_output=True,
                text=True,
                timeout=1.5,
                check=False,
            )
            if proc.returncode == 0 and proc.stdout.strip():
                return int(proc.stdout.strip().splitlines()[0].strip())
        except Exception:
            pass
        return None


_HW_MONITOR = _HardwareSafetyMonitor()


@contextmanager
def _acquire_hybrid_backend(
    has_cuda: bool,
    has_cpu_fallback: bool,
    *,
    allow_cpu_spill: bool = True,
    gpu_wait_before_spill_sec: float = 0.06,
) -> Iterator[str]:
    """
    Acquire either 'gpu' or 'cpu' execution slot safely without straggler tail stalls:
      1. Prefer GPU when available and within safe temperature (< 78C).
      2. Wait briefly (default 60ms) for a GPU slot before spilling to CPU so fast GPU ops
         never prematurely dump work onto a 20x slower CPU slot.
      3. Only spill to CPU when GPU is genuinely backed up (or overheated) and CPU load < 80%.
      4. Heavy DBNet detection passes allow_cpu_spill=False unless GPU is overheated, avoiding
         2.5s CPU straggler tails while letting CPU assist with lighter recognition batches.
    """
    if not has_cuda or _GPU_MAX_CONCURRENT <= 0:
        if has_cpu_fallback and _HYBRID_CPU_SLOTS > 0:
            if _CPU_HYBRID_SEMAPHORE.acquire(blocking=True):
                try:
                    yield "cpu"
                finally:
                    _CPU_HYBRID_SEMAPHORE.release()
                return
        yield "cpu"
        return

    gpu_hot = _HW_MONITOR.is_gpu_overheated()
    if not gpu_hot:
        wait_s = gpu_wait_before_spill_sec if (allow_cpu_spill and has_cpu_fallback and _HYBRID_CPU_SLOTS > 0) else None
        if wait_s is None:
            if _GPU_INFER_SEMAPHORE.acquire(blocking=True):
                try:
                    yield "gpu"
                finally:
                    _GPU_INFER_SEMAPHORE.release()
                return
        elif _GPU_INFER_SEMAPHORE.acquire(blocking=True, timeout=wait_s):
            try:
                yield "gpu"
            finally:
                _GPU_INFER_SEMAPHORE.release()
            return

    if (
        (allow_cpu_spill or gpu_hot)
        and has_cpu_fallback
        and _HYBRID_CPU_SLOTS > 0
        and _HW_MONITOR.is_cpu_headroom_available()
        and _CPU_HYBRID_SEMAPHORE.acquire(blocking=False)
    ):
        try:
            yield "cpu"
        finally:
            _CPU_HYBRID_SEMAPHORE.release()
        return

    if gpu_hot:
        time.sleep(_GPU_COOLDOWN_SEC)
    if _GPU_INFER_SEMAPHORE.acquire(blocking=True):
        try:
            yield "gpu"
        finally:
            _GPU_INFER_SEMAPHORE.release()
        return
    yield "cpu"


def _session_uses_cuda(session: object) -> bool:
    try:
        return "CUDAExecutionProvider" in session.get_providers()  # type: ignore[attr-defined]
    except Exception:
        return False


def _is_cuda_available() -> bool:
    try:
        import onnxruntime as ort

        device_pref = os.getenv("ORT_DEVICE", "auto").strip().lower()
        return device_pref != "cpu" and "CUDAExecutionProvider" in ort.get_available_providers()
    except Exception:
        return False


def _topological_sort_onnx_graph(graph: object) -> None:
    """Topologically sort ONNX graph nodes after Cast insertions from FP16 conversion."""
    deps_set: set[str] = {init.name for init in graph.initializer if init.name}  # type: ignore[attr-defined]
    if hasattr(graph, "sparse_initializer"):
        for s_init in graph.sparse_initializer:  # type: ignore[attr-defined]
            if s_init.values.name:
                deps_set.add(s_init.values.name)
    for inp in graph.input:  # type: ignore[attr-defined]
        if inp.name:
            deps_set.add(inp.name)

    graph_nodes = list(graph.node)  # type: ignore[attr-defined]
    sorted_idx: set[int] = set()
    sorted_nodes: list[object] = []
    prev_len = -1
    last_failed = ""

    while len(sorted_idx) != len(graph_nodes):
        if len(sorted_idx) == prev_len:
            raise RuntimeError(
                f"ONNX graph topological sort stalled ({len(sorted_idx)}/{len(graph_nodes)}, node={last_failed})"
            )
        prev_len = len(sorted_idx)
        for idx, node in enumerate(graph_nodes):
            if idx in sorted_idx:
                continue
            ready = True
            for inp_name in node.input:
                if inp_name and inp_name not in deps_set:
                    ready = False
                    last_failed = node.name or node.op_type
                    break
            if ready:
                sorted_nodes.append(node)
                sorted_idx.add(idx)
                for out_name in node.output:
                    if out_name:
                        deps_set.add(out_name)

    graph.ClearField("node")  # type: ignore[attr-defined]
    graph.node.extend(sorted_nodes)  # type: ignore[attr-defined]


def _prepare_gpu_fp16_model(model_path: Path) -> Path | None:
    """Convert FP32 ONNX model to mixed-precision FP16 (Tensor Core) with disk cache on NVMe."""
    if not _ORT_GPU_FP16 or not _is_cuda_available():
        return None
    try:
        stat = model_path.stat()
    except OSError:
        return None

    cache_root = Path(os.getenv("NVME_TMP_DIR", "/var/tmp/ocr-nvme")) / "_fp16_cache"
    cache_name = f"{model_path.stem}.{_FP16_CACHE_VERSION}.{stat.st_size}_{stat.st_mtime_ns}.fp16.onnx"
    cache_path = cache_root / cache_name
    if cache_path.exists() and cache_path.stat().st_size > 1024:
        return cache_path

    try:
        import onnx
        from onnxruntime.transformers.float16 import DEFAULT_OP_BLOCK_LIST, convert_float_to_float16

        cache_root.mkdir(parents=True, exist_ok=True)
        t0 = time.perf_counter()
        op_block_list = sorted(set(DEFAULT_OP_BLOCK_LIST) | _FP16_EXTRA_OP_BLOCK_LIST)
        model_fp32 = onnx.load(str(model_path))
        try:
            model_fp16 = convert_float_to_float16(
                model_fp32,
                keep_io_types=True,
                op_block_list=op_block_list,
                disable_shape_infer=False,
            )
        except Exception as shape_exc:
            logger.info(
                "FP16 shape inference fallback for %s (%s); retrying with disable_shape_infer=True",
                model_path.name,
                shape_exc,
            )
            model_fp32 = onnx.load(str(model_path))
            model_fp16 = convert_float_to_float16(
                model_fp32,
                keep_io_types=True,
                op_block_list=op_block_list,
                disable_shape_infer=True,
            )

        _topological_sort_onnx_graph(model_fp16.graph)
        tmp_path = cache_root / f".{cache_name}.{os.getpid()}.tmp"
        onnx.save(model_fp16, str(tmp_path))
        os.replace(tmp_path, cache_path)
        logger.info(
            "Converted %s -> mixed-precision FP16 Tensor Core cache %s in %.2fs (%.1f MB -> %.1f MB)",
            model_path.name,
            cache_path.name,
            time.perf_counter() - t0,
            stat.st_size / (1024.0 * 1024.0),
            cache_path.stat().st_size / (1024.0 * 1024.0),
        )
        return cache_path
    except Exception as exc:
        logger.warning("FP16 conversion skipped for %s (%s); keeping FP32", model_path.name, exc)
        return None


def _validate_gpu_fp16_session(session: object, sample_shape: tuple[int, ...]) -> bool:
    """Run a single GPU forward pass to verify FP16 produces finite, non-degenerate outputs."""
    try:
        if not _session_uses_cuda(session):
            return False
        inp_name = session.get_inputs()[0].name  # type: ignore[attr-defined]
        rng = np.random.default_rng(42)
        dummy = rng.uniform(-0.8, 0.8, size=sample_shape).astype(np.float32)
        out = session.run(None, {inp_name: dummy})[0]  # type: ignore[attr-defined]
        if out is None or out.size == 0 or not bool(np.all(np.isfinite(out))):
            return False
        if float(np.max(np.abs(out))) <= 1e-6:
            return False
        return True
    except Exception as exc:
        logger.warning("GPU FP16 sanity check failed (%s); falling back to FP32", exc)
        return False


def _create_gpu_preferred_session(
    model_path: Path,
    *,
    mem_limit_mb: int,
    sanity_shape: tuple[int, ...],
) -> tuple[object, bool]:
    """Create ONNX Runtime session using FP16 Tensor Cores when enabled & validated, else FP32."""
    import onnxruntime as ort

    providers = _get_ort_providers(mem_limit_mb=mem_limit_mb)
    fp16_path = _prepare_gpu_fp16_model(model_path)
    if fp16_path is not None:
        try:
            sess_fp16 = ort.InferenceSession(
                str(fp16_path),
                sess_options=_create_ort_session_options(),
                providers=providers,
            )
            if _validate_gpu_fp16_session(sess_fp16, sanity_shape):
                return sess_fp16, True
            del sess_fp16
            logger.warning(
                "FP16 session for %s failed numerical sanity check; removing cache and falling back to FP32",
                model_path.name,
            )
            try:
                fp16_path.unlink(missing_ok=True)
            except OSError:
                pass
        except Exception as exc:
            logger.warning(
                "Failed loading FP16 session for %s (%s); removing cache and falling back to FP32",
                model_path.name,
                exc,
            )
            try:
                fp16_path.unlink(missing_ok=True)
            except OSError:
                pass

    sess_fp32 = ort.InferenceSession(
        str(model_path),
        sess_options=_create_ort_session_options(),
        providers=providers,
    )
    return sess_fp32, False


def _get_ort_providers(mem_limit_mb: int | None = None) -> list[object]:
    """Select CUDAExecutionProvider when available (unless ORT_DEVICE=cpu), with safe CPU fallback."""
    import onnxruntime as ort

    device_pref = os.getenv("ORT_DEVICE", "auto").strip().lower()
    available = ort.get_available_providers()
    if device_pref != "cpu" and "CUDAExecutionProvider" in available:
        if hasattr(ort, "preload_dlls"):
            try:
                ort.preload_dlls(cuda=True, cudnn=True)
            except Exception:
                pass
        default_limit = int(os.getenv("ORT_GPU_MEM_LIMIT_MB", "2048"))
        eff_limit = max(512, mem_limit_mb if mem_limit_mb is not None else default_limit)
        cuda_opts = {
            "device_id": int(os.getenv("ORT_CUDA_DEVICE_ID", "0")),
            "arena_extend_strategy": "kSameAsRequested",
            "gpu_mem_limit": eff_limit * 1024 * 1024,
            "cudnn_conv_algo_search": "HEURISTIC",
            "cudnn_conv_use_max_workspace": "0",
            "do_copy_in_default_stream": True,
        }
        return [("CUDAExecutionProvider", cuda_opts), "CPUExecutionProvider"]
    return ["CPUExecutionProvider"]


def _create_ort_session_options(intra_threads: int | None = None) -> object:
    import onnxruntime as ort

    opts = ort.SessionOptions()
    opts.graph_optimization_level = ort.GraphOptimizationLevel.ORT_ENABLE_EXTENDED
    opts.execution_mode = ort.ExecutionMode.ORT_SEQUENTIAL
    if intra_threads is not None:
        opts.intra_op_num_threads = max(1, intra_threads)
    else:
        try:
            avail_cpus = len(os.sched_getaffinity(0))  # type: ignore[attr-defined]
        except Exception:
            avail_cpus = os.cpu_count() or 4
        opts.intra_op_num_threads = max(1, min(avail_cpus, 4))
    opts.inter_op_num_threads = 1
    return opts


def _order_points_clockwise(pts: np.ndarray) -> np.ndarray:
    """Order 4 box vertices as [TL, TR, BR, BL]."""
    idx = np.lexsort((pts[:, 1], pts[:, 0]))
    sorted_pts = pts[idx]
    left = sorted_pts[:2]
    right = sorted_pts[2:]
    tl, bl = (left[0], left[1]) if left[0, 1] <= left[1, 1] else (left[1], left[0])
    tr, br = (right[0], right[1]) if right[0, 1] <= right[1, 1] else (right[1], right[0])
    return np.array([tl, tr, br, bl], dtype=np.float32)


def _sort_boxes_reading_order(boxes: list[tuple[int, int, int, int]]) -> list[tuple[int, int, int, int]]:
    """Sort boxes top-to-bottom, grouping boxes on the same visual line left-to-right."""
    if len(boxes) <= 1:
        return boxes
    sorted_boxes = sorted(boxes, key=lambda b: (b[1], b[0]))
    for i in range(len(sorted_boxes) - 1):
        for j in range(i, -1, -1):
            b1 = sorted_boxes[j]
            b2 = sorted_boxes[j + 1]
            avg_h = 0.5 * ((b1[3] - b1[1]) + (b2[3] - b2[1]))
            same_line_tol = max(10.0, avg_h * 0.45)
            if abs(b2[1] - b1[1]) < same_line_tol and b2[0] < b1[0]:
                sorted_boxes[j], sorted_boxes[j + 1] = sorted_boxes[j + 1], sorted_boxes[j]
            else:
                break
    return sorted_boxes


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
    """PP-OCRv6 Medium Det ONNX text detector (DBNet v6) with OpenCV morphological line fallback."""

    name = "ppocrv6_medium_det_onnx"

    def __init__(self, model_path: Path | None = None) -> None:
        self.model_path = model_path
        self._session = None
        self._cpu_session = None
        self._is_fp16 = False
        if model_path is not None and model_path.exists():
            try:
                import onnxruntime as ort

                self._session, self._is_fp16 = _create_gpu_preferred_session(
                    model_path,
                    mem_limit_mb=1536,
                    sanity_shape=(1, 3, 256, 256),
                )
                logger.info(
                    "Loaded ONNX text detector: %s (precision=%s, providers=%s)",
                    model_path,
                    "FP16-TensorCore" if self._is_fp16 else "FP32",
                    self._session.get_providers(),
                )
                if _session_uses_cuda(self._session) and _HYBRID_CPU_SLOTS > 0:
                    self._cpu_session = ort.InferenceSession(
                        str(model_path),
                        sess_options=_create_ort_session_options(intra_threads=_CPU_HELPER_INTRA_THREADS),
                        providers=["CPUExecutionProvider"],
                    )
                    logger.info(
                        "Loaded Hybrid CPU detector helper: %s (precision=FP32, slots=%d, max_cpu=%.0f%%, max_gpu_temp=%dC)",
                        model_path.name,
                        _HYBRID_CPU_SLOTS,
                        _CPU_OCR_MAX_PERCENT,
                        _GPU_MAX_TEMP_C,
                    )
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

    def _detect_onnx(
        self,
        image_rgb: np.ndarray,
        limit_side_len: int | None = None,
        min_side_floor: int = 736,
        thresh: float = 0.25,
        box_thresh: float = 0.45,
        unclip_ratio: float = 1.6,
    ) -> list[tuple[int, int, int, int]]:
        eff_limit_side = limit_side_len if limit_side_len is not None else _DET_LIMIT_SIDE_LEN
        orig_h, orig_w = image_rgb.shape[:2]
        max_side = max(orig_h, orig_w)
        min_side = min(orig_h, orig_w)

        ratio = 1.0
        if max_side > eff_limit_side:
            ratio = float(eff_limit_side) / float(max_side)
        elif min_side < min_side_floor:
            ratio = min(
                float(min_side_floor) / float(max(1, min_side)),
                float(eff_limit_side) / float(max(1, max_side)),
            )

        resize_h = max(32, int(round(orig_h * ratio / 32.0)) * 32)
        resize_w = max(32, int(round(orig_w * ratio / 32.0)) * 32)

        # PP-OCRv6_det_medium expects BGR channel order per inference.yml
        bgr = cv2.cvtColor(image_rgb, cv2.COLOR_RGB2BGR)
        interp = cv2.INTER_AREA if resize_w < orig_w else cv2.INTER_LINEAR
        resized = cv2.resize(bgr, (resize_w, resize_h), interpolation=interp).astype(np.float32) / 255.0
        norm = ((resized - _DET_MEAN_BGR) / _DET_STD_BGR).transpose(2, 0, 1)[None, ...]

        has_cuda = _session_uses_cuda(self._session)
        # Keep DBNet detection on GPU unless overheated/OOM (GPU is ~40x faster than CPU on 1280px convnets)
        with _acquire_hybrid_backend(
            has_cuda,
            self._cpu_session is not None,
            allow_cpu_spill=False,
        ) as backend:
            active_sess = self._cpu_session if (backend == "cpu" and self._cpu_session is not None) else self._session
            inp_name = active_sess.get_inputs()[0].name
            try:
                prob_map = active_sess.run(None, {inp_name: norm})[0][0, 0]
            except Exception as exc:
                if backend == "gpu" and self._cpu_session is not None:
                    logger.warning("GPU detector OOM/error (%s); falling back to CPU session", exc)
                    cpu_inp = self._cpu_session.get_inputs()[0].name
                    prob_map = self._cpu_session.run(None, {cpu_inp: norm})[0][0, 0]
                else:
                    raise
        map_h, map_w = prob_map.shape[:2]

        binary = (prob_map > thresh).astype(np.uint8) * 255
        kernel = cv2.getStructuringElement(cv2.MORPH_RECT, (2, 2))
        binary = cv2.dilate(binary, kernel, iterations=1)

        contours, _ = cv2.findContours(binary, cv2.RETR_LIST, cv2.CHAIN_APPROX_SIMPLE)
        scale_x = orig_w / float(map_w)
        scale_y = orig_h / float(map_h)

        boxes: list[tuple[int, int, int, int]] = []
        for cnt in contours[:1500]:
            if len(cnt) < 4:
                continue
            rect = cv2.minAreaRect(cnt)
            (cx, cy), (rw, rh), angle = rect
            if min(rw, rh) < 3.0:
                continue

            # Fast box confidence score inside contour polygon
            bx, by, bw, bh = cv2.boundingRect(cnt)
            xmin = max(0, min(bx, map_w - 1))
            ymin = max(0, min(by, map_h - 1))
            xmax = max(xmin + 1, min(bx + bw, map_w))
            ymax = max(ymin + 1, min(by + bh, map_h))
            mask = np.zeros((ymax - ymin, xmax - xmin), dtype=np.uint8)
            shifted = cnt.copy()
            shifted[:, 0, 0] -= xmin
            shifted[:, 0, 1] -= ymin
            cv2.fillPoly(mask, [shifted], 1)
            score = float(cv2.mean(prob_map[ymin:ymax, xmin:xmax], mask=mask)[0])
            if score < box_thresh:
                continue

            # DBNet polygon unclip expansion (area * unclip_ratio / perimeter)
            area = abs(cv2.contourArea(cnt))
            perimeter = cv2.arcLength(cnt, True)
            if perimeter <= 1e-3 or area <= 1e-3:
                continue
            distance = (area * unclip_ratio) / perimeter
            expanded_rect = ((cx, cy), (rw + 2.0 * distance, rh + 2.0 * distance), angle)
            if min(expanded_rect[1][0], expanded_rect[1][1]) < 5.0:
                continue

            pts = _order_points_clockwise(cv2.boxPoints(expanded_rect))
            pts[:, 0] = np.clip(pts[:, 0] * scale_x, 0.0, float(orig_w - 1))
            pts[:, 1] = np.clip(pts[:, 1] * scale_y, 0.0, float(orig_h - 1))

            x1 = int(math.floor(float(np.min(pts[:, 0]))))
            y1 = int(math.floor(float(np.min(pts[:, 1]))))
            x2 = int(math.ceil(float(np.max(pts[:, 0]))))
            y2 = int(math.ceil(float(np.max(pts[:, 1]))))
            box_w = x2 - x1
            box_h = y2 - y1
            if box_w < 4 or box_h < 4:
                continue

            # 8% vertical padding preserves stacked Vietnamese diacritics (ể, ệ, ộ, ứ)
            pad_v = int(round(max(1.0, min(6.0, box_h * 0.08))))
            y1 = max(0, y1 - pad_v)
            y2 = min(orig_h, y2 + pad_v)
            boxes.append((x1, y1, min(orig_w, x2), y2))

        return _sort_boxes_reading_order(boxes)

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
        return _sort_boxes_reading_order(boxes)


class OnnxMultiScriptRecognizer:
    """Offline ONNX recognizer routing VieSVTR v7 (vi), PP-OCR Latin (en/fr), PP-OCR Cyrillic (ru)."""

    name = "onnx_multiscript_rec"

    def __init__(self, models_dir: Path) -> None:
        self.models_dir = models_dir
        self._sessions: dict[str, object] = {}
        self._cpu_sessions: dict[str, object] = {}
        self._fp16_families: dict[str, bool] = {}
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

                target_h = 64 if key == "viesvtr_v7" else 48
                sess, is_fp16 = _create_gpu_preferred_session(
                    model_path,
                    mem_limit_mb=2048,
                    sanity_shape=(1, 3, target_h, 256),
                )
                self._sessions[key] = sess
                self._fp16_families[key] = is_fp16
                dict_path = self.models_dir / dict_name
                if dict_path.exists():
                    chars = [line.rstrip("\r\n") for line in dict_path.read_text(encoding="utf-8").splitlines()]
                    self._charsets[key] = [""] + chars
                logger.info(
                    "Loaded ONNX recognizer plugin %s from %s (precision=%s, providers=%s)",
                    key,
                    model_path,
                    "FP16-TensorCore" if is_fp16 else "FP32",
                    self._sessions[key].get_providers(),  # type: ignore[attr-defined]
                )
                if _session_uses_cuda(self._sessions[key]) and _HYBRID_CPU_SLOTS > 0:
                    self._cpu_sessions[key] = ort.InferenceSession(
                        str(model_path),
                        sess_options=_create_ort_session_options(intra_threads=_CPU_HELPER_INTRA_THREADS),
                        providers=["CPUExecutionProvider"],
                    )
                    logger.info("Loaded Hybrid CPU recognizer helper for %s (precision=FP32)", key)
            except Exception as exc:
                logger.warning("Failed loading recognizer %s: %s", model_path, exc)

    @property
    def loaded_models(self) -> list[str]:
        return sorted(self._sessions.keys())

    def resolve_active_family(self, preferred_lang: LanguageCode) -> str | None:
        if not self._sessions:
            return None
        family = (
            "ppocr_cyrillic"
            if preferred_lang == "ru"
            else "viesvtr_v7"
            if preferred_lang == "vi"
            else "ppocr_latin"
        )
        if family in self._sessions:
            return family
        return next(iter(self._sessions.keys()))

    def recognize_line(
        self,
        crop_rgb: np.ndarray,
        preferred_lang: LanguageCode,
    ) -> tuple[str, float]:
        active_family = self.resolve_active_family(preferred_lang)
        if active_family is None:
            # No ONNX weights mounted in dev/CI sandbox — return empty text cleanly
            return "", 0.0
        session = self._sessions[active_family]
        if crop_rgb.shape[0] > crop_rgb.shape[1] * 1.5:
            crop_rgb = cv2.rotate(crop_rgb, cv2.ROTATE_90_COUNTERCLOCKWISE)
        return self._run_ctc_session(
            session,
            self._charsets.get(active_family, []),
            crop_rgb,
            target_h=64 if active_family == "viesvtr_v7" else 48,
            max_w=1600 if active_family == "viesvtr_v7" else 640,
            w_stride=4 if active_family == "viesvtr_v7" else 1,
        )

    def recognize_lines_batch(
        self,
        crops_rgb: list[np.ndarray],
        preferred_lang: LanguageCode,
        batch_size: int | None = None,
    ) -> list[tuple[str, float]]:
        """Batch-recognize multiple text line crops in sorted width buckets (massive GPU speedup)."""
        if not crops_rgb:
            return []
        active_family = self.resolve_active_family(preferred_lang)
        if active_family is None:
            return [("", 0.0)] * len(crops_rgb)

        session = self._sessions[active_family]
        charset = self._charsets.get(active_family, [])
        target_h = 64 if active_family == "viesvtr_v7" else 48
        max_w = 1600 if active_family == "viesvtr_v7" else 640
        w_stride = 4 if active_family == "viesvtr_v7" else 1
        eff_batch = max(1, batch_size or _REC_BATCH_SIZE)

        prepared: list[tuple[int, np.ndarray, int]] = []
        for idx, crop in enumerate(crops_rgb):
            if crop.shape[0] > crop.shape[1] * 1.5:
                crop = cv2.rotate(crop, cv2.ROTATE_90_COUNTERCLOCKWISE)
            h, w = crop.shape[:2]
            raw_w = int(math.ceil(target_h * (w / float(max(1, h)))))
            if w_stride > 1:
                raw_w = int(math.ceil(raw_w / float(w_stride)) * w_stride)
            target_w = max(32, min(max_w, raw_w))
            interp = cv2.INTER_AREA if h > target_h else cv2.INTER_LINEAR
            resized = cv2.resize(crop, (target_w, target_h), interpolation=interp)
            prepared.append((idx, resized, target_w))

        # Sort by width so crops in the same mini-batch have similar widths (minimal padding)
        prepared.sort(key=lambda item: item[2])
        results: list[tuple[str, float]] = [("", 0.0)] * len(crops_rgb)
        use_cuda = _session_uses_cuda(session)
        cpu_session = self._cpu_sessions.get(active_family)

        # Build width-aware mini-batches so full GPU batches launch in fewer kernels without VRAM spikes
        is_fp16 = self._fp16_families.get(active_family, False)
        max_width_budget = 16384 if (use_cuda and is_fp16) else (12288 if use_cuda else 8192)
        idx_cursor = 0
        while idx_cursor < len(prepared):
            chunk: list[tuple[int, np.ndarray, int]] = []
            while idx_cursor < len(prepared) and len(chunk) < eff_batch:
                cand = prepared[idx_cursor]
                cand_bucket_w = min(max_w, max(64, int(math.ceil(cand[2] / 64.0)) * 64))
                if chunk and (len(chunk) + 1) * cand_bucket_w > max_width_budget:
                    break
                chunk.append(cand)
                idx_cursor += 1

            chunk_max_w = max(item[2] for item in chunk)
            # Quantize batch width to multiples of 64 so cuDNN reuses cached plans
            bucket_w = min(max_w, max(64, int(math.ceil(chunk_max_w / 64.0)) * 64))
            if w_stride > 1 and bucket_w % w_stride != 0:
                bucket_w = min(max_w, int(math.ceil(bucket_w / float(w_stride)) * w_stride))

            # Right-pad with normalized +1.0 (white paper background)
            batch_tensor = np.ones((len(chunk), 3, target_h, bucket_w), dtype=np.float32)
            for b_i, (_, resized_rgb, tw) in enumerate(chunk):
                norm = ((resized_rgb.astype(np.float32) / 255.0) - 0.5) / 0.5
                batch_tensor[b_i, :, :, :tw] = norm.transpose(2, 0, 1)

            # Allow CPU spillover on smaller/medium recognition batches only if GPU stays busy > 80ms
            allow_spill = (len(chunk) * bucket_w) <= 4096
            with _acquire_hybrid_backend(
                use_cuda,
                cpu_session is not None,
                allow_cpu_spill=allow_spill,
                gpu_wait_before_spill_sec=0.08,
            ) as backend:
                active_sess = cpu_session if (backend == "cpu" and cpu_session is not None) else session
                inp_name = active_sess.get_inputs()[0].name  # type: ignore[attr-defined]
                try:
                    logits_batch = active_sess.run(None, {inp_name: batch_tensor})[0]  # type: ignore[attr-defined]
                except Exception as exc:
                    if backend == "gpu" and cpu_session is not None:
                        logger.warning(
                            "GPU recognizer OOM/error on batch (%d x %d): %s; falling back to CPU session",
                            len(chunk),
                            bucket_w,
                            exc,
                        )
                        cpu_inp = cpu_session.get_inputs()[0].name  # type: ignore[attr-defined]
                        logits_batch = cpu_session.run(None, {cpu_inp: batch_tensor})[0]  # type: ignore[attr-defined]
                    else:
                        raise

            for b_i, (orig_idx, _, _) in enumerate(chunk):
                results[orig_idx] = self._decode_ctc_logits(logits_batch[b_i], charset)

        return results

    @staticmethod
    def _decode_ctc_logits(logits: np.ndarray, charset: list[str]) -> tuple[str, float]:
        # Fast argmax + winning-class softmax without allocating full (T, C) probability matrix
        indices = np.argmax(logits, axis=-1)
        max_vals = np.max(logits, axis=-1)
        denom = np.sum(np.exp(logits - max_vals[:, None]), axis=-1)
        probs = 1.0 / np.maximum(denom, 1e-12)
        chars: list[str] = []
        confs: list[float] = []
        prev = -1
        charset_len = len(charset)
        for i, prob in zip(indices.tolist(), probs.tolist()):
            if i > 0:
                confs.append(1.0 if prob > 1.0 else (0.0 if prob < 0.0 else prob))
                if i != prev and i < charset_len:
                    chars.append(charset[i])
            prev = i
        avg_conf = sum(confs) / len(confs) if confs else 0.0
        return "".join(chars).strip(), round(avg_conf, 4)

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
        raw_w = int(math.ceil(target_h * (w / float(max(1, h)))))
        if w_stride > 1:
            raw_w = int(math.ceil(raw_w / float(w_stride)) * w_stride)
        target_w = max(32, min(max_w, raw_w))
        interp = cv2.INTER_AREA if h > target_h else cv2.INTER_LINEAR
        resized = cv2.resize(crop_rgb, (target_w, target_h), interpolation=interp).astype(np.float32) / 255.0
        norm = ((resized - 0.5) / 0.5).transpose(2, 0, 1)[None, ...]
        inp_name = session.get_inputs()[0].name  # type: ignore[attr-defined]
        if _session_uses_cuda(session):
            with _GPU_INFER_SEMAPHORE:
                logits = session.run(None, {inp_name: norm})[0][0]  # type: ignore[attr-defined]
        else:
            logits = session.run(None, {inp_name: norm})[0][0]  # type: ignore[attr-defined]
        return OnnxMultiScriptRecognizer._decode_ctc_logits(logits, charset)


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
        # OpenCV C++ TIFF/PNG/JPEG decode releases Python GIL across all threads (~2-3x faster than Pillow)
        bgr = cv2.imread(str(image_path), cv2.IMREAD_COLOR)
        if bgr is not None and bgr.size > 0:
            arr = cv2.cvtColor(bgr, cv2.COLOR_BGR2RGB)
            height_px, width_px = arr.shape[:2]
        else:
            with Image.open(image_path) as img:
                rgb_img = img.convert("RGB")
                width_px, height_px = rgb_img.size
                arr = np.asarray(rgb_img)

        boxes = self.detector.detect_lines(arr)
        ocr_lines: list[OcrLine] = []
        lang_counts: dict[str, int] = {}

        primary_lang: LanguageCode = languages[0] if languages else "vi"
        valid_items: list[tuple[tuple[int, int, int, int], np.ndarray]] = []
        for box in boxes:
            x1, y1, x2, y2 = box
            crop = arr[y1:y2, x1:x2]
            if crop.size == 0:
                continue
            valid_items.append((box, crop))

        batch_fn = getattr(self.recognizer, "recognize_lines_batch", None)
        if callable(batch_fn) and valid_items:
            primary_results = batch_fn([crop for _, crop in valid_items], primary_lang)
        else:
            primary_results = [
                self.recognizer.recognize_line(crop, primary_lang) for _, crop in valid_items
            ]

        for ((x1, y1, x2, y2), crop), (text, conf) in zip(valid_items, primary_results):
            if not text or conf < 0.25:
                continue
            routed_lang = self.router.route_text(text, languages)
            # Only re-recognize if router maps to a DIFFERENT loaded ONNX recognizer family
            if routed_lang != primary_lang and routed_lang in languages:
                same_model = (
                    isinstance(self.recognizer, OnnxMultiScriptRecognizer)
                    and self.recognizer.resolve_active_family(routed_lang)
                    == self.recognizer.resolve_active_family(primary_lang)
                )
                if not same_model:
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
