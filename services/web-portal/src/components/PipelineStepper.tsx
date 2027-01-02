import type { PipelineStageSummary, QueueDepthSummary } from "../types/ops";

interface PipelineStepperProps {
  pipeline: PipelineStageSummary;
  queues: QueueDepthSummary;
  activeWorkers: number;
  pendingIndexingCount?: number;
  pendingQcCount?: number;
  pendingSignCount?: number;
  signedCount?: number;
}

export function PipelineStepper({
  pipeline,
  queues,
  activeWorkers,
  pendingIndexingCount = 0,
  pendingQcCount = 0,
  pendingSignCount = 0,
  signedCount = 0,
}: PipelineStepperProps) {
  const totalQueued = queues.high + queues.normal + queues.low;

  const stages = [
    {
      id: "MOD-01",
      name: "Scan & Cleanup",
      line1: `${pipeline.totalPages} trang • raw-scan`,
      line2: "",
      tone: "emerald" as const,
    },
    {
      id: "MOD-03",
      name: "Queue Orchestrator",
      line1: `${totalQueued} chờ`,
      line2: `H:${queues.high} N:${queues.normal} L:${queues.low}`,
      tone: queues.dlq > 0 ? ("rose" as const) : totalQueued > 0 ? ("amber" as const) : ("emerald" as const),
    },
    {
      id: "MOD-02",
      name: "OCR & PDF/A",
      line1: `${activeWorkers} node • ${pipeline.completedJobs} xong / ${pipeline.failedJobs} lỗi`,
      line2: "",
      tone:
        activeWorkers === 0
          ? ("rose" as const)
          : pipeline.failedJobs > 0
            ? ("amber" as const)
            : ("emerald" as const),
    },
    {
      id: "MOD-04",
      name: "Biên mục Metadata",
      line1: `${pendingIndexingCount} VB chờ biên mục`,
      line2: "",
      tone: pendingIndexingCount > 0 ? ("amber" as const) : ("emerald" as const),
    },
    {
      id: "MOD-05",
      name: "Kiểm tra QC",
      line1: `${pendingQcCount} văn bản chờ QC`,
      line2: "",
      tone: pendingQcCount > 0 ? ("amber" as const) : ("emerald" as const),
    },
    {
      id: "MOD-06",
      name: "Ký số PKCS#11",
      line1:
        pendingSignCount > 0
          ? `${pendingSignCount} chờ ký số`
          : signedCount > 0
            ? `${signedCount} đã ký số`
            : "Sẵn sàng ký",
      line2: "",
      tone: pendingSignCount > 0 ? ("amber" as const) : ("emerald" as const),
    },
    {
      id: "MOD-07",
      name: "Đóng gói SIP/AIP",
      line1: signedCount > 0 ? `${signedCount} VB sẵn sàng` : "Sẵn sàng",
      line2: "",
      tone: "emerald" as const,
    },
    {
      id: "MOD-08",
      name: "Giám sát & Ca",
      line1: activeWorkers > 0 ? `${activeWorkers} node hoạt động` : "Chờ kết nối",
      line2: "",
      tone: activeWorkers > 0 ? ("emerald" as const) : ("amber" as const),
    },
  ];

  const toneCardClasses = {
    emerald:
      "border-[#9fdac3] bg-gradient-to-b from-[#f0fbf6]/95 to-[#e1f6ed]/90 text-[#13382c] shadow-[0_10px_22px_-7px_rgba(18,110,82,0.22),0_3px_8px_-2px_rgba(18,110,82,0.12),inset_0_1px_0_rgba(255,255,255,0.95)] hover:border-[#7ecdad] hover:shadow-[0_14px_28px_-8px_rgba(18,110,82,0.28)]",
    amber:
      "border-[#f0c97d] bg-gradient-to-b from-[#fffbf0]/95 to-[#fef1d4]/90 text-[#4d2f06] shadow-[0_10px_22px_-7px_rgba(176,110,12,0.22),0_3px_8px_-2px_rgba(176,110,12,0.12),inset_0_1px_0_rgba(255,255,255,0.95)] hover:border-[#e6b454] hover:shadow-[0_14px_28px_-8px_rgba(176,110,12,0.28)]",
    rose:
      "border-[#eea9b6] bg-gradient-to-b from-[#fff5f7]/95 to-[#fde5e9]/90 text-[#5a1423] shadow-[0_10px_22px_-7px_rgba(180,42,68,0.22),0_3px_8px_-2px_rgba(180,42,68,0.12),inset_0_1px_0_rgba(255,255,255,0.95)] hover:border-[#e48698] hover:shadow-[0_14px_28px_-8px_rgba(180,42,68,0.28)]",
  };

  const subToneClasses = {
    emerald: "text-[#296e57]",
    amber: "text-[#925a0d]",
    rose: "text-[#a1273e]",
  };

  return (
    <section className="glass-surface rounded-2xl p-5">
      <div className="mb-3.5 flex items-center justify-between gap-2">
        <h2 className="text-xs font-bold tracking-wider text-[#1a2b46] uppercase">
          Pipeline Stage Monitor — 8 Giai Đoạn TT05/2025/TT-BNV
        </h2>
        {queues.dlq > 0 && (
          <span className="rounded-full border border-rose-200/90 bg-rose-50/90 px-3 py-0.5 text-xs font-semibold text-rose-600">
            DLQ: {queues.dlq} job lỗi cần xử lý
          </span>
        )}
      </div>

      <div className="relative">
        <div
          aria-hidden="true"
          className="pointer-events-none absolute top-1/2 right-4 left-4 hidden h-[1.5px] -translate-y-1/2 bg-gradient-to-r from-[#cfddee] via-[#bed2ea] to-[#cfddee] xl:block"
        />

        <div className="relative grid grid-cols-2 gap-2.5 sm:grid-cols-4 xl:grid-cols-8">
          {stages.map((st) => (
            <div
              key={st.id}
              className={`flex min-h-[78px] flex-col justify-center rounded-xl border px-3 py-2.5 backdrop-blur-sm transition hover:-translate-y-0.5 ${toneCardClasses[st.tone]}`}
            >
              <div className="text-xs font-bold leading-snug">{st.name}</div>
              {st.line1 && (
                <div className={`mt-1 text-[11px] leading-tight ${subToneClasses[st.tone]}`}>
                  {st.line1}
                </div>
              )}
              {st.line2 && (
                <div className={`mt-0.5 truncate text-[10px] leading-tight ${subToneClasses[st.tone]}`}>
                  {st.line2}
                </div>
              )}
            </div>
          ))}
        </div>
      </div>
    </section>
  );
}
