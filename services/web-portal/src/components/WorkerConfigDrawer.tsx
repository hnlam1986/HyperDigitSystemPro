import { useEffect, useMemo, useState } from "react";
import { AlertTriangle, Cpu, HardDrive, Save, ShieldAlert, X } from "lucide-react";
import {
  ApiValidationError,
  formatCpuCoresToSpec,
  opsApi,
  parseCpuSpecToCores,
} from "../api/opsApi";
import type { WorkerConfig, WorkerHeartbeat } from "../types/ops";

interface WorkerConfigDrawerProps {
  worker: WorkerHeartbeat | null;
  onClose: () => void;
  onSaved: (nodeId: string, warnings: string[]) => void;
}

const RAM_PER_PROCESS_GB = 3.0;

export function WorkerConfigDrawer({
  worker,
  onClose,
  onSaved,
}: WorkerConfigDrawerProps) {
  const [maxProcesses, setMaxProcesses] = useState(4);
  const [selectedCores, setSelectedCores] = useState<number[]>([]);
  const [queuePrefetch, setQueuePrefetch] = useState(8);
  const [scheduleWindow, setScheduleWindow] = useState("00:00-23:59");
  const [acceptNewJobs, setAcceptNewJobs] = useState(true);
  const [gpuMaxConcurrent, setGpuMaxConcurrent] = useState(2);
  const [hybridCpuSlots, setHybridCpuSlots] = useState(2);
  const [gpuMaxTempC, setGpuMaxTempC] = useState(78);
  const [cpuOcrMaxPercent, setCpuOcrMaxPercent] = useState(80);
  const [recBatchSize, setRecBatchSize] = useState(16);
  const [saving, setSaving] = useState(false);
  const [serverErrors, setServerErrors] = useState<string[]>([]);
  const [errorBanner, setErrorBanner] = useState<string | null>(null);

  useEffect(() => {
    if (!worker) return;
    const safeMaxProcs = Math.max(1, worker.capabilities.recommended_max_processes);
    setMaxProcesses(Math.min(worker.active_config.max_processes, safeMaxProcs));
    const parsed = parseCpuSpecToCores(worker.active_config.cpu_cores_affinity);
    const allowedSet = new Set(worker.capabilities.cpu_allowed_list);
    const validInitial = parsed.filter((c) => allowedSet.has(c));
    setSelectedCores(
      validInitial.length > 0 ? validInitial : worker.capabilities.cpu_allowed_list
    );
    setQueuePrefetch(Math.min(16, Math.max(1, worker.active_config.queue_prefetch)));
    setScheduleWindow(worker.active_config.schedule_window);
    setAcceptNewJobs(worker.active_config.accept_new_jobs);
    const gpuSafe = worker.capabilities.gpu_available
      ? Math.max(1, worker.capabilities.gpu_recommended_max_concurrent ?? 2)
      : 0;
    setGpuMaxConcurrent(
      Math.min(gpuSafe, Math.max(0, worker.active_config.gpu_max_concurrent ?? gpuSafe))
    );
    setHybridCpuSlots(Math.min(2, Math.max(0, worker.active_config.hybrid_cpu_slots ?? 2)));
    setGpuMaxTempC(Math.min(78, Math.max(60, worker.active_config.gpu_max_temp_c ?? 78)));
    setCpuOcrMaxPercent(Math.min(80, Math.max(30, worker.active_config.cpu_ocr_max_percent ?? 80)));
    setRecBatchSize(Math.min(16, Math.max(1, worker.active_config.rec_batch_size ?? 16)));
    setServerErrors([]);
    setErrorBanner(null);
  }, [worker]);

  const cpuAffinitySpec = useMemo(
    () => formatCpuCoresToSpec(selectedCores),
    [selectedCores]
  );

  if (!worker) return null;

  const caps = worker.capabilities;
  const metrics = worker.runtime_metrics;
  const isOffline = worker.status === "OFFLINE";
  const estimatedRamGb = maxProcesses * RAM_PER_PROCESS_GB;
  const exceedsRamSafe =
    caps.ram_safe_limit_gb > 0 && estimatedRamGb > caps.ram_safe_limit_gb;
  const exceedsRecommended = maxProcesses > caps.recommended_max_processes;

  const gpuAvailable = Boolean(caps.gpu_available);
  const gpuVramMb = caps.gpu_vram_total_mb ?? 0;
  const gpuRecMax = gpuAvailable
    ? Math.max(1, caps.gpu_recommended_max_concurrent ?? 2)
    : 0;
  const gpuHardMax = gpuRecMax;
  const hybridCpuHardMax = Math.min(2, Math.max(1, caps.max_cpu_cores));
  const safeMaxProcesses = Math.max(1, caps.recommended_max_processes);

  const hybridWarnings: string[] = [];

  const toggleCore = (core: number) => {
    setSelectedCores((prev) => {
      if (prev.includes(core)) {
        if (prev.length === 1) return prev; // Keep at least 1 CPU core selected
        return prev.filter((c) => c !== core);
      }
      return [...prev, core].sort((a, b) => a - b);
    });
  };

  const handleSubmit = async (e: React.FormEvent) => {
    e.preventDefault();
    setSaving(true);
    setErrorBanner(null);
    setServerErrors([]);

    const payload: WorkerConfig = {
      max_processes: maxProcesses,
      cpu_cores_affinity: cpuAffinitySpec,
      queue_prefetch: queuePrefetch,
      schedule_window: scheduleWindow.trim(),
      accept_new_jobs: acceptNewJobs,
      gpu_max_concurrent: gpuAvailable ? gpuMaxConcurrent : 0,
      hybrid_cpu_slots: hybridCpuSlots,
      gpu_max_temp_c: gpuMaxTempC,
      cpu_ocr_max_percent: cpuOcrMaxPercent,
      rec_batch_size: recBatchSize,
      updated_by: "mod08-ops-admin",
    };

    try {
      const resp = await opsApi.updateWorkerConfig(worker.node_id, payload);
      onSaved(worker.node_id, resp.warnings || []);
      onClose();
    } catch (err) {
      if (err instanceof ApiValidationError) {
        setErrorBanner(
          err.status === 422
            ? `HTTP 422 Unprocessable Entity — ${err.message}`
            : err.message
        );
        setServerErrors(err.errors);
      } else {
        setErrorBanner(err instanceof Error ? err.message : "Lỗi cập nhật cấu hình.");
      }
    } finally {
      setSaving(false);
    }
  };

  return (
    <div className="fixed inset-0 z-50 flex justify-end bg-[#12233f]/35 backdrop-blur-sm">
      <div className="app-canvas flex h-full w-full max-w-lg flex-col border-l border-white/85 shadow-[-24px_0_60px_-12px_rgba(18,38,76,0.28)]">
        <div className="flex items-center justify-between border-b border-[#d4e2f3] bg-white/75 px-5 py-4 backdrop-blur-xl">
          <div>
            <h3 className="text-base font-bold text-[#13223b]">
              Cấu hình phân tải Worker (Hot-Reload)
            </h3>
            <p className="mt-0.5 text-xs text-[#5b708d]">
              Node: <span className="font-mono font-semibold text-[#2b5fd4]">{worker.node_id}</span>{" "}
              • {caps.cgroup_v2_detected ? "cgroup v2 detected" : "Host mode"}
            </p>
          </div>
          <button
            type="button"
            onClick={onClose}
            className="btn-glass rounded-xl p-1.5 transition"
          >
            <X className="h-4 w-4" />
          </button>
        </div>

        <form onSubmit={handleSubmit} className="flex flex-1 flex-col overflow-hidden">
          <div className="flex-1 space-y-4 overflow-y-auto p-5">
            {/* Hardware Capabilities Summary */}
            <div className="glass-surface grid grid-cols-3 gap-2.5 rounded-2xl p-3.5 text-xs">
              <div>
                <div className="flex items-center gap-1 font-medium text-[#5a6f8c]">
                  <Cpu className="h-3.5 w-3.5 text-[#2b5fd4]" /> Trần CPU
                </div>
                <div className="mt-1 font-bold text-[#13223b]">
                  {caps.max_cpu_cores} cores
                  {metrics.cpu_temp_c != null && (
                    <span
                      className={`ml-1.5 font-mono text-[11px] font-semibold ${
                        metrics.cpu_temp_c >= 80
                          ? "text-rose-600"
                          : metrics.cpu_temp_c >= 70
                            ? "text-amber-600"
                            : "text-[#16795c]"
                      }`}
                    >
                      ({metrics.cpu_temp_c.toFixed(0)}°C)
                    </span>
                  )}
                </div>
                <div className="text-[11px] text-[#5d728f]">
                  Khuyến nghị ≤ {caps.recommended_max_processes}
                </div>
              </div>
              <div>
                <div className="font-medium text-[#5a6f8c]">RAM an toàn (85%)</div>
                <div className="mt-1 font-bold text-[#13223b]">
                  {caps.ram_safe_limit_gb.toFixed(1)} GB
                </div>
                <div className="text-[11px] text-[#5d728f]">
                  Tổng {caps.ram_total_gb.toFixed(1)} GB
                </div>
              </div>
              <div>
                <div className="flex items-center gap-1 font-medium text-[#5a6f8c]">
                  <HardDrive className="h-3.5 w-3.5 text-[#179470]" /> NVMe trống
                </div>
                <div className="mt-1 font-bold text-[#13223b]">
                  {caps.nvme_free_gb.toFixed(1)} GB
                </div>
                <div className="text-[11px] text-[#5d728f]">/var/tmp/ocr-nvme</div>
              </div>
            </div>

            {/* CPU Processes & Affinity Card */}
            <div className="glass-surface space-y-4 rounded-2xl p-4">
              {/* max_processes slider locked to [1, recommended_max_processes] */}
              <div>
                <div className="flex items-center justify-between text-sm">
                  <label className="font-semibold text-[#1c2b45]">
                    Số tiến trình OCR (<code className="font-mono text-xs text-[#3b5478]">max_processes</code>)
                  </label>
                  <span className="font-mono text-base font-bold text-[#2b5fd4]">
                    {maxProcesses} / {safeMaxProcesses}
                  </span>
                </div>
                <input
                  type="range"
                  min={1}
                  max={safeMaxProcesses}
                  value={maxProcesses}
                  onChange={(e) => setMaxProcesses(Number(e.target.value))}
                  className="mt-2 w-full accent-[#2f66df]"
                />
                <div className="mt-1 flex justify-between text-[11px] text-[#5d728f]">
                  <span>1</span>
                  <span>Khóa trần an toàn = Khuyến nghị ({safeMaxProcesses})</span>
                  <span>CPU: {caps.max_cpu_cores}</span>
                </div>

                {exceedsRecommended && !exceedsRamSafe && (
                  <div className="mt-2 flex items-start gap-2 rounded-xl border border-amber-200 bg-amber-50/90 p-2.5 text-xs text-amber-800">
                    <AlertTriangle className="mt-0.5 h-4 w-4 shrink-0 text-amber-600" />
                    <span>
                      Vượt mức khuyến nghị ({caps.recommended_max_processes} processes). Có thể làm tăng độ trễ I/O nếu chạy đồng thời nhiều bản vẽ khổ lớn.
                    </span>
                  </div>
                )}

                {exceedsRamSafe && (
                  <div className="mt-2 flex items-start gap-2 rounded-xl border border-rose-200 bg-rose-50/90 p-2.5 text-xs text-rose-700">
                    <ShieldAlert className="mt-0.5 h-4 w-4 shrink-0 text-rose-600" />
                    <span>
                      Ước tính RAM ({estimatedRamGb.toFixed(1)} GB) vượt trần an toàn{" "}
                      {caps.ram_safe_limit_gb.toFixed(1)} GB — Backend MOD-03 sẽ từ chối bằng HTTP 422.
                    </span>
                  </div>
                )}
              </div>

              {/* CPU Core Affinity chips restricted to cpu_allowed_list */}
              <div className="border-t border-[#dde8f5] pt-3.5">
                <div className="flex items-center justify-between text-sm">
                  <label className="font-semibold text-[#1c2b45]">
                    Gắn nhân CPU (<code className="font-mono text-xs text-[#3b5478]">cpu_cores_affinity</code>)
                  </label>
                  <span className="glass-chip rounded-full px-2.5 py-0.5 font-mono text-[11px] font-semibold text-[#2b5fd4]">
                    {cpuAffinitySpec || "(trống)"}
                  </span>
                </div>
                <p className="mt-0.5 text-xs text-[#5d728f]">
                  Chỉ cho phép chọn trong <code>cpu_allowed_list</code> của cgroup v2:
                </p>
                <div className="mt-2.5 flex flex-wrap gap-1.5">
                  {caps.cpu_allowed_list.map((core) => {
                    const active = selectedCores.includes(core);
                    return (
                      <button
                        key={core}
                        type="button"
                        onClick={() => toggleCore(core)}
                        className={`rounded-lg border px-2.5 py-1 font-mono text-xs font-semibold transition ${
                          active
                            ? "border-[#7ca7ee] bg-gradient-to-b from-[#eaf2ff] to-[#d9e8ff] text-[#2152be] shadow-[0_4px_10px_-3px_rgba(37,88,196,0.28),inset_0_1px_0_rgba(255,255,255,0.9)]"
                            : "btn-glass text-[#607593]"
                        }`}
                      >
                        CPU {core}
                      </button>
                    );
                  })}
                </div>
              </div>

              {/* Queue Prefetch & Schedule Window */}
              <div className="grid grid-cols-2 gap-3 border-t border-[#dde8f5] pt-3.5">
                <div>
                  <label className="block text-xs font-semibold text-[#3f5370]">
                    Queue Prefetch
                  </label>
                  <input
                    type="number"
                    min={1}
                    max={16}
                    value={queuePrefetch}
                    onChange={(e) => setQueuePrefetch(Math.min(16, Math.max(1, Number(e.target.value))))}
                    className="glass-subcard mt-1 w-full rounded-xl px-3 py-2 text-sm font-semibold text-[#13223b] focus:border-[#376fe4] focus:bg-white focus:outline-none"
                  />
                </div>
                <div>
                  <label className="block text-xs font-semibold text-[#3f5370]">
                    Khung giờ chạy (HH:MM-HH:MM)
                  </label>
                  <input
                    type="text"
                    value={scheduleWindow}
                    onChange={(e) => setScheduleWindow(e.target.value)}
                    placeholder="00:00-23:59"
                    className="glass-subcard mt-1 w-full rounded-xl px-3 py-2 font-mono text-sm font-semibold text-[#13223b] focus:border-[#376fe4] focus:bg-white focus:outline-none"
                  />
                </div>
              </div>
            </div>

            {/* Hybrid GPU + CPU & Hardware Safety Controls */}
            <div className="glass-surface space-y-3.5 rounded-2xl p-4">
              <div className="flex flex-wrap items-center justify-between gap-2">
                <div className="text-xs font-bold tracking-wide text-[#2456c4] uppercase">
                  Tăng tốc Hybrid GPU + CPU & Bảo vệ thiết bị
                </div>
                {gpuAvailable ? (
                  <span className="badge-mint rounded-full px-2.5 py-0.5 font-mono text-[10px] font-semibold">
                    {caps.gpu_name || "NVIDIA GPU"} • {Math.round(gpuVramMb / 1024)}GB
                    {metrics.gpu_temp_c != null ? ` • ${metrics.gpu_temp_c}°C` : ""}
                  </span>
                ) : (
                  <span className="glass-chip rounded-full px-2.5 py-0.5 text-[10px] font-semibold">
                    CPU-Only Node
                  </span>
                )}
              </div>

              {gpuAvailable && (
                <div>
                  <div className="flex items-center justify-between text-xs">
                    <span className="font-medium text-[#3f5370]">
                      Luồng GPU song song (<code>gpu_max_concurrent</code>)
                    </span>
                    <span className="font-mono font-bold text-[#2b5fd4]">
                      {gpuMaxConcurrent} / {gpuHardMax} (Khuyến nghị ≤ {gpuRecMax})
                    </span>
                  </div>
                  <input
                    type="range"
                    min={0}
                    max={gpuHardMax}
                    value={gpuMaxConcurrent}
                    onChange={(e) => setGpuMaxConcurrent(Number(e.target.value))}
                    className="mt-1.5 w-full accent-[#2f66df]"
                  />
                </div>
              )}

              <div>
                <div className="flex items-center justify-between text-xs">
                  <span className="font-medium text-[#3f5370]">
                    Slot CPU phụ (<code>hybrid_cpu_slots</code>)
                  </span>
                  <span className="font-mono font-bold text-indigo-600">
                    {hybridCpuSlots} / {hybridCpuHardMax} (Khuyến nghị ≤ 2)
                  </span>
                </div>
                <input
                  type="range"
                  min={0}
                  max={hybridCpuHardMax}
                  value={hybridCpuSlots}
                  onChange={(e) => setHybridCpuSlots(Number(e.target.value))}
                  className="mt-1.5 w-full accent-indigo-600"
                />
              </div>

              <div className="grid grid-cols-2 gap-3">
                <div>
                  <div className="flex items-center justify-between text-[11px]">
                    <span className="font-medium text-[#3f5370]">Trần nhiệt GPU</span>
                    <span className="font-mono font-bold text-amber-600">
                      {gpuMaxTempC}°C / 78°C
                    </span>
                  </div>
                  <input
                    type="range"
                    min={60}
                    max={78}
                    value={gpuMaxTempC}
                    onChange={(e) => setGpuMaxTempC(Number(e.target.value))}
                    className="mt-1 w-full accent-amber-500"
                  />
                </div>

                <div>
                  <div className="flex items-center justify-between text-[11px]">
                    <span className="font-medium text-[#3f5370]">Trần tải CPU phụ</span>
                    <span className="font-mono font-bold text-[#16795c]">
                      {cpuOcrMaxPercent}% / 80%
                    </span>
                  </div>
                  <input
                    type="range"
                    min={30}
                    max={80}
                    step={5}
                    value={cpuOcrMaxPercent}
                    onChange={(e) => setCpuOcrMaxPercent(Number(e.target.value))}
                    className="mt-1 w-full accent-[#179470]"
                  />
                </div>
              </div>

              <div>
                <div className="flex items-center justify-between text-xs">
                  <span className="font-medium text-[#3f5370]">
                    Gom lô dòng chữ OCR (<code>rec_batch_size</code>)
                  </span>
                  <span className="font-mono font-bold text-cyan-700">
                    {recBatchSize} / 16 (An toàn tối đa: 16)
                  </span>
                </div>
                <input
                  type="range"
                  min={1}
                  max={16}
                  value={recBatchSize}
                  onChange={(e) => setRecBatchSize(Number(e.target.value))}
                  className="mt-1.5 w-full accent-cyan-600"
                />
              </div>

              {hybridWarnings.length > 0 && (
                <div className="flex items-start gap-2 rounded-xl border border-amber-200 bg-amber-50/90 p-2.5 text-[11px] text-amber-800">
                  <AlertTriangle className="mt-0.5 h-4 w-4 shrink-0 text-amber-600" />
                  <ul className="list-disc space-y-0.5 pl-3.5">
                    {hybridWarnings.map((wMsg, idx) => (
                      <li key={idx}>{wMsg}</li>
                    ))}
                  </ul>
                </div>
              )}
            </div>

            {/* Drain mode toggle */}
            <label className="glass-surface flex cursor-pointer items-start gap-3 rounded-2xl p-4">
              <input
                type="checkbox"
                checked={acceptNewJobs}
                onChange={(e) => setAcceptNewJobs(e.target.checked)}
                className="mt-0.5 h-4 w-4 rounded accent-[#2f66df]"
              />
              <div>
                <div className="text-sm font-semibold text-[#13223b]">
                  Nhận job mới (<code className="font-mono text-xs text-[#3b5478]">accept_new_jobs</code>)
                </div>
                <div className="mt-0.5 text-xs text-[#5d728f]">
                  Bỏ tích để chuyển sang chế độ <strong className="text-[#1c2b45]">DRAIN</strong> (rút hết job đang chạy rồi dừng nhận mới để bảo trì node, không cắt ngang trang đang OCR).
                </div>
              </div>
            </label>

            {errorBanner && (
              <div className="rounded-xl border border-rose-200 bg-rose-50/95 p-3 text-xs text-rose-800 shadow-sm">
                <div className="font-semibold">{errorBanner}</div>
                {serverErrors.length > 0 && (
                  <ul className="mt-1 list-disc space-y-0.5 pl-4">
                    {serverErrors.map((msg, i) => (
                      <li key={i}>{msg}</li>
                    ))}
                  </ul>
                )}
              </div>
            )}
          </div>

          <div className="flex items-center justify-end gap-2.5 border-t border-[#d4e2f3] bg-white/75 px-5 py-3.5 backdrop-blur-xl">
            <button
              type="button"
              onClick={onClose}
              className="btn-glass rounded-xl px-4 py-2 text-sm font-semibold transition"
            >
              Đóng
            </button>
            <button
              type="submit"
              disabled={saving || isOffline}
              className="btn-brand-active inline-flex items-center gap-2 rounded-xl px-4 py-2 text-sm font-semibold transition disabled:cursor-not-allowed disabled:opacity-50"
            >
              <Save className="h-4 w-4" />
              {isOffline
                ? "Node OFFLINE"
                : saving
                  ? "Đang áp dụng..."
                  : "Lưu & Áp dụng nóng"}
            </button>
          </div>
        </form>
      </div>
    </div>
  );
}

