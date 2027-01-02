"""Tests for cgroup v2 auto-detect, CPU affinity parsing, self-clamp & schedule window."""

from __future__ import annotations

from datetime import datetime
from pathlib import Path

from mod02_worker.capabilities import (
    detect_capabilities,
    format_cpu_list,
    is_within_schedule_window,
    parse_cpu_list,
    self_clamp_config,
)
from mod02_worker.models import WorkerCapabilities, WorkerConfig


def test_parse_and_format_cpu_list() -> None:
    cpus = parse_cpu_list("0-3,6,8-9")
    assert cpus == [0, 1, 2, 3, 6, 8, 9]
    assert format_cpu_list(cpus) == "0-3,6,8-9"


def test_detect_capabilities_prefers_cgroup_v2(tmp_path: Path) -> None:
    cg_dir = tmp_path / "cgroup"
    cg_dir.mkdir()
    # 4 cores quota (400000 / 100000) and 16 GiB memory limit
    (cg_dir / "cpu.max").write_text("400000 100000\n", encoding="utf-8")
    (cg_dir / "memory.max").write_text(str(16 * (1024**3)) + "\n", encoding="utf-8")

    nvme_dir = tmp_path / "nvme"
    caps = detect_capabilities(nvme_dir, cgroup_root=cg_dir)

    assert caps.cgroup_v2_detected is True
    assert caps.max_cpu_cores <= 4
    assert caps.ram_total_gb <= 16.0
    assert caps.ram_safe_limit_gb == round(caps.ram_total_gb * 0.85, 2)
    assert caps.recommended_max_processes >= 1
    assert caps.nvme_free_gb > 0.0


def test_self_clamp_config_enforces_cpu_ram_and_allowed_cores() -> None:
    caps = WorkerCapabilities(
        max_cpu_cores=16,
        cpu_allowed_list=list(range(16)),
        ram_total_gb=40.0,
        ram_safe_limit_gb=34.0,  # 34 // 3.0 = 11 max safe processes
        nvme_free_gb=200.0,
        recommended_max_processes=11,
        cgroup_v2_detected=True,
    )
    oversized = WorkerConfig(
        max_processes=32,
        cpu_cores_affinity="0-31",
        queue_prefetch=256,
        schedule_window="07:00-23:00",
        accept_new_jobs=True,
    )

    clamped, reasons = self_clamp_config(oversized, caps)
    assert clamped.max_processes == 11
    assert clamped.cpu_cores_affinity == "0-15"
    assert clamped.queue_prefetch <= 16 * 8
    assert len(reasons) >= 3


def test_schedule_window_daytime_and_overnight() -> None:
    assert is_within_schedule_window("07:00-23:00", now_dt=datetime(2026, 12, 30, 14, 30)) is True
    assert is_within_schedule_window("07:00-23:00", now_dt=datetime(2026, 12, 30, 3, 15)) is False
    assert is_within_schedule_window("22:00-06:00", now_dt=datetime(2026, 12, 30, 23, 45)) is True
    assert is_within_schedule_window("22:00-06:00", now_dt=datetime(2026, 12, 30, 2, 15)) is True
    assert is_within_schedule_window("22:00-06:00", now_dt=datetime(2026, 12, 30, 12, 0)) is False

