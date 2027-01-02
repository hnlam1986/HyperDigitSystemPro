"""Auto-detect container/host capabilities (cgroup v2 -> Host), CPU affinity & self-clamp."""

from __future__ import annotations

import logging
import math
import os
import subprocess
from datetime import datetime, time
from pathlib import Path
from zoneinfo import ZoneInfo

import psutil

from .models import WorkerCapabilities, WorkerConfig

logger = logging.getLogger(__name__)


def parse_cpu_list(spec: str) -> list[int]:
    """Parse Linux CPU range notation such as '0-3,6,8-9' into a sorted unique list."""
    result: set[int] = set()
    for part in spec.split(","):
        token = part.strip()
        if not token:
            continue
        if "-" in token:
            pieces = token.split("-", 1)
            start, end = int(pieces[0].strip()), int(pieces[1].strip())
            if start < 0 or end < start:
                raise ValueError(f"Invalid CPU range token: {token!r}")
            result.update(range(start, end + 1))
        else:
            val = int(token)
            if val < 0:
                raise ValueError(f"Invalid negative CPU index: {val}")
            result.add(val)
    if not result:
        raise ValueError(f"CPU list specification is empty: {spec!r}")
    return sorted(result)


def format_cpu_list(cpus: list[int]) -> str:
    """Format a list of CPU indices into compact Linux range notation (e.g. '0-3,6')."""
    ordered = sorted(set(cpus))
    if not ordered:
        return "0"
    ranges: list[str] = []
    start = prev = ordered[0]
    for cpu in ordered[1:]:
        if cpu == prev + 1:
            prev = cpu
        else:
            ranges.append(f"{start}-{prev}" if start != prev else str(start))
            start = prev = cpu
    ranges.append(f"{start}-{prev}" if start != prev else str(start))
    return ",".join(ranges)


def _read_cgroup_cpu_quota(cgroup_root: Path) -> tuple[int | None, bool]:
    cpu_max_path = cgroup_root / "cpu.max"
    if not cpu_max_path.exists():
        return None, False
    try:
        raw = cpu_max_path.read_text(encoding="utf-8").strip()
        parts = raw.split()
        if len(parts) >= 2 and parts[0] != "max":
            quota = int(parts[0])
            period = int(parts[1])
            if quota > 0 and period > 0:
                return max(1, math.floor(quota / period)), True
        return None, True
    except Exception as exc:
        logger.debug("Unable to read %s: %s", cpu_max_path, exc)
        return None, False


def _read_cgroup_memory_limit_bytes(cgroup_root: Path) -> tuple[int | None, bool]:
    mem_max_path = cgroup_root / "memory.max"
    if not mem_max_path.exists():
        return None, False
    try:
        raw = mem_max_path.read_text(encoding="utf-8").strip()
        if raw != "max":
            val = int(raw)
            if val > 0:
                return val, True
        return None, True
    except Exception as exc:
        logger.debug("Unable to read %s: %s", mem_max_path, exc)
        return None, False


def _read_cgroup_cpuset_allowed(cgroup_root: Path) -> list[int] | None:
    """Read container-level allowed CPU cores from cgroup v2 cpuset (unaffected by sched_setaffinity)."""
    for fname in ("cpuset.cpus.effective", "cpuset.cpus"):
        p = cgroup_root / fname
        if not p.exists():
            continue
        try:
            raw = p.read_text(encoding="utf-8").strip()
            if raw:
                return parse_cpu_list(raw)
        except Exception as exc:
            logger.debug("Unable to read %s: %s", p, exc)
    return None


def _get_allowed_cpus(cgroup_root: Path = Path("/sys/fs/cgroup")) -> list[int]:
    cg_cpus = _read_cgroup_cpuset_allowed(cgroup_root)
    if cg_cpus:
        return cg_cpus
    if hasattr(os, "sched_getaffinity"):
        try:
            return sorted(os.sched_getaffinity(0))
        except Exception:
            pass
    count = os.cpu_count() or 1
    return list(range(count))


def probe_cpu_temp_c() -> float | None:
    """Read Linux CPU package temperature (C) via psutil or /sys/class/hwmon & thermal_zone."""
    if hasattr(psutil, "sensors_temperatures"):
        try:
            temps = psutil.sensors_temperatures() or {}
            for key in ("coretemp", "k10temp", "zenpower", "cpu_thermal", "acpitz"):
                entries = temps.get(key)
                if not entries:
                    continue
                pkg = [e.current for e in entries if e.label and "package" in e.label.lower() and e.current > 0]
                if pkg:
                    return round(float(max(pkg)), 1)
                vals = [e.current for e in entries if e.current and e.current > 0]
                if vals:
                    return round(float(max(vals)), 1)
        except Exception:
            pass

    # Fallback: read Linux sysfs hwmon (coretemp / k10temp) or thermal_zone directly
    try:
        hwmon_root = Path("/sys/class/hwmon")
        if hwmon_root.exists():
            for hw in sorted(hwmon_root.glob("hwmon*")):
                name_file = hw / "name"
                if not name_file.exists():
                    continue
                sensor_name = name_file.read_text(encoding="utf-8", errors="ignore").strip().lower()
                if sensor_name not in ("coretemp", "k10temp", "zenpower", "x86_pkg_temp"):
                    continue
                vals: list[float] = []
                for tf in sorted(hw.glob("temp*_input")):
                    try:
                        raw = int(tf.read_text(encoding="utf-8").strip())
                        if 5000 <= raw <= 130000:
                            vals.append(raw / 1000.0)
                    except Exception:
                        continue
                if vals:
                    return round(max(vals), 1)
    except Exception:
        pass

    try:
        tz_root = Path("/sys/class/thermal")
        if tz_root.exists():
            for tz in sorted(tz_root.glob("thermal_zone*")):
                type_f = tz / "type"
                temp_f = tz / "temp"
                if not (type_f.exists() and temp_f.exists()):
                    continue
                tz_type = type_f.read_text(encoding="utf-8", errors="ignore").strip().lower()
                if "pkg" in tz_type or "cpu" in tz_type:
                    raw = int(temp_f.read_text(encoding="utf-8").strip())
                    if 5000 <= raw <= 130000:
                        return round(raw / 1000.0, 1)
    except Exception:
        pass

    return None


def probe_gpu_telemetry() -> dict[str, int | str | bool | None]:
    """Query NVIDIA GPU static & live telemetry via nvidia-smi (safe no-op if no GPU)."""
    try:
        proc = subprocess.run(
            [
                "nvidia-smi",
                "--query-gpu=name,memory.total,memory.used,temperature.gpu,utilization.gpu",
                "--format=csv,noheader,nounits",
            ],
            capture_output=True,
            text=True,
            timeout=1.5,
            check=False,
        )
        if proc.returncode == 0 and proc.stdout.strip():
            parts = [p.strip() for p in proc.stdout.strip().splitlines()[0].split(",")]
            if len(parts) >= 5:
                vram_total = int(float(parts[1]))
                rec_conc = max(1, min(4, vram_total // 2200))
                return {
                    "gpu_available": True,
                    "gpu_name": parts[0],
                    "gpu_vram_total_mb": vram_total,
                    "gpu_vram_used_mb": int(float(parts[2])),
                    "gpu_temp_c": int(float(parts[3])),
                    "gpu_util_percent": int(float(parts[4])),
                    "gpu_recommended_max_concurrent": rec_conc,
                }
    except Exception:
        pass
    return {
        "gpu_available": False,
        "gpu_name": None,
        "gpu_vram_total_mb": 0,
        "gpu_vram_used_mb": None,
        "gpu_temp_c": None,
        "gpu_util_percent": None,
        "gpu_recommended_max_concurrent": 0,
    }


def detect_capabilities(
    nvme_tmp_dir: Path,
    cgroup_root: Path = Path("/sys/fs/cgroup"),
) -> WorkerCapabilities:
    """Detect effective CPU, RAM and NVMe capabilities preferring cgroup v2 over host."""
    cpu_allowed = _get_allowed_cpus(cgroup_root)
    cg_cpu_cores, cg_cpu_found = _read_cgroup_cpu_quota(cgroup_root)
    max_cpu_cores = min(len(cpu_allowed), cg_cpu_cores) if cg_cpu_cores is not None else len(cpu_allowed)
    max_cpu_cores = max(1, max_cpu_cores)

    host_ram_bytes = psutil.virtual_memory().total
    cg_mem_bytes, cg_mem_found = _read_cgroup_memory_limit_bytes(cgroup_root)
    effective_ram_bytes = (
        min(host_ram_bytes, cg_mem_bytes) if cg_mem_bytes is not None else host_ram_bytes
    )
    ram_total_gb = round(effective_ram_bytes / (1024**3), 2)
    ram_safe_limit_gb = round(ram_total_gb * 0.85, 2)

    disk_probe = nvme_tmp_dir
    try:
        disk_probe.mkdir(parents=True, exist_ok=True)
    except OSError:
        disk_probe = nvme_tmp_dir.parent if nvme_tmp_dir.parent.exists() else Path(".")
    try:
        nvme_free_gb = round(psutil.disk_usage(str(disk_probe)).free / (1024**3), 2)
    except Exception:
        nvme_free_gb = 0.0

    # ~3.0 GB RAM per OCR+MRC process (PP-OCRv6 Medium Det + VieSVTR v7 + veraPDF)
    recommended_max_processes = max(1, min(max_cpu_cores, int(ram_safe_limit_gb // 3.0)))
    gpu_info = probe_gpu_telemetry()

    return WorkerCapabilities(
        max_cpu_cores=max_cpu_cores,
        cpu_allowed_list=cpu_allowed,
        ram_total_gb=ram_total_gb,
        ram_safe_limit_gb=ram_safe_limit_gb,
        nvme_free_gb=nvme_free_gb,
        recommended_max_processes=recommended_max_processes,
        cgroup_v2_detected=bool(cg_cpu_found or cg_mem_found),
        gpu_available=bool(gpu_info["gpu_available"]),
        gpu_name=str(gpu_info["gpu_name"]) if gpu_info["gpu_name"] else None,
        gpu_vram_total_mb=int(gpu_info["gpu_vram_total_mb"] or 0),
        gpu_recommended_max_concurrent=int(gpu_info["gpu_recommended_max_concurrent"] or 0),
    )


def self_clamp_config(
    config: WorkerConfig,
    caps: WorkerCapabilities,
) -> tuple[WorkerConfig, list[str]]:
    """Clamp worker config safely within detected cgroup v2/host hardware limits."""
    reasons: list[str] = []
    clamped_processes = config.max_processes

    if clamped_processes > caps.max_cpu_cores:
        reasons.append(
            f"max_processes={clamped_processes} exceeds max_cpu_cores={caps.max_cpu_cores}; "
            f"clamped to {caps.max_cpu_cores}"
        )
        clamped_processes = caps.max_cpu_cores

    allowed_set = set(caps.cpu_allowed_list)
    try:
        requested_cpus = parse_cpu_list(config.cpu_cores_affinity)
    except ValueError as exc:
        reasons.append(f"invalid cpu_cores_affinity={config.cpu_cores_affinity!r} ({exc}); reset to allowed cores")
        requested_cpus = caps.cpu_allowed_list[:clamped_processes]

    valid_cpus = sorted(cpu for cpu in requested_cpus if cpu in allowed_set)
    if len(valid_cpus) != len(requested_cpus):
        disallowed = sorted(set(requested_cpus) - allowed_set)
        reasons.append(f"cpu_cores_affinity contained disallowed cores {disallowed}; filtered to allowed list")

    if not valid_cpus:
        valid_cpus = caps.cpu_allowed_list[: max(1, min(clamped_processes, len(caps.cpu_allowed_list)))]
        reasons.append(f"cpu_cores_affinity had no valid cores; fallback to {format_cpu_list(valid_cpus)}")

    if len(valid_cpus) > caps.max_cpu_cores:
        valid_cpus = valid_cpus[: caps.max_cpu_cores]
        reasons.append(
            f"cpu_cores_affinity span trimmed to max_cpu_cores={caps.max_cpu_cores}: {format_cpu_list(valid_cpus)}"
        )

    clamped_prefetch = max(1, config.queue_prefetch)
    if clamped_prefetch > clamped_processes * 8:
        new_prefetch = clamped_processes * 8
        reasons.append(
            f"queue_prefetch={clamped_prefetch} excessive for max_processes={clamped_processes}; "
            f"clamped to {new_prefetch}"
        )
        clamped_prefetch = new_prefetch

    # Warn if estimated RAM (3.0 GB/process) exceeds ram_safe_limit_gb
    est_ram_gb = clamped_processes * 3.0
    if caps.ram_safe_limit_gb >= 3.0 and est_ram_gb > caps.ram_safe_limit_gb:
        ram_cap = max(1, int(caps.ram_safe_limit_gb // 3.0))
        reasons.append(
            f"estimated RAM {est_ram_gb:.1f}GB exceeds ram_safe_limit_gb={caps.ram_safe_limit_gb:.2f}GB; "
            f"clamped max_processes to {ram_cap}"
        )
        clamped_processes = min(clamped_processes, ram_cap)

    clamped_gpu_conc = max(0, min(4, config.gpu_max_concurrent))
    if not caps.gpu_available:
        clamped_gpu_conc = 0
    else:
        gpu_safe_max = max(1, caps.gpu_recommended_max_concurrent or 2)
        if clamped_gpu_conc > gpu_safe_max:
            reasons.append(
                f"gpu_max_concurrent={clamped_gpu_conc} exceeds recommended safe bound ({gpu_safe_max} for {caps.gpu_vram_total_mb}MB); clamped to {gpu_safe_max}"
            )
            clamped_gpu_conc = gpu_safe_max

    max_hybrid_cpu = min(2, caps.max_cpu_cores)
    clamped_hybrid_cpu = max(0, min(max_hybrid_cpu, config.hybrid_cpu_slots))
    if config.hybrid_cpu_slots > max_hybrid_cpu:
        reasons.append(
            f"hybrid_cpu_slots={config.hybrid_cpu_slots} exceeds safe limit {max_hybrid_cpu}; clamped to {max_hybrid_cpu}"
        )

    clamped_gpu_temp = max(60, min(78, config.gpu_max_temp_c))
    clamped_cpu_pct = max(30, min(80, config.cpu_ocr_max_percent))
    clamped_rec_batch = max(1, min(16, config.rec_batch_size))

    clamped = config.model_copy(
        update={
            "max_processes": clamped_processes,
            "cpu_cores_affinity": format_cpu_list(valid_cpus),
            "queue_prefetch": clamped_prefetch,
            "gpu_max_concurrent": clamped_gpu_conc,
            "hybrid_cpu_slots": clamped_hybrid_cpu,
            "gpu_max_temp_c": clamped_gpu_temp,
            "cpu_ocr_max_percent": clamped_cpu_pct,
            "rec_batch_size": clamped_rec_batch,
        }
    )
    return clamped, reasons


def apply_cpu_affinity(cpu_cores_affinity: str) -> bool:
    """Apply soft CPU pinning via os.sched_setaffinity on Linux."""
    cpus = set(parse_cpu_list(cpu_cores_affinity))
    if hasattr(os, "sched_setaffinity"):
        try:
            os.sched_setaffinity(0, cpus)
            logger.info("Applied os.sched_setaffinity(%s)", sorted(cpus))
            return True
        except OSError as exc:
            logger.warning("Failed to apply os.sched_setaffinity(%s): %s", sorted(cpus), exc)
            return False
    logger.debug("os.sched_setaffinity not supported on this OS; skipping soft-pinning for %s", sorted(cpus))
    return False


def is_within_schedule_window(
    schedule_window: str,
    tz_name: str = "Asia/Ho_Chi_Minh",
    now_dt: datetime | None = None,
) -> bool:
    """Check whether current local time falls within 'HH:MM-HH:MM' schedule window."""
    start_str, end_str = schedule_window.split("-", 1)
    sh, sm = (int(x) for x in start_str.split(":"))
    eh, em = (int(x) for x in end_str.split(":"))
    start_t = time(sh, sm)
    end_t = time(eh, em)

    if now_dt is None:
        try:
            now_dt = datetime.now(ZoneInfo(tz_name))
        except Exception:
            now_dt = datetime.now()
    current = now_dt.time().replace(second=0, microsecond=0)

    if start_t <= end_t:
        return start_t <= current <= end_t
    # Overnight window (e.g., 22:00-06:00)
    return current >= start_t or current <= end_t

